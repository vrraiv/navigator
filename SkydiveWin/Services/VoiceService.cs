using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SkydiveWin.Services;

/// <summary>
/// Local Push-to-Talk voice capture (NAudio with high-quality resampling to 16 kHz mono + DSP cleanup)
/// and hardware-optimized on-device speech-to-text transcription (Whisper.net with CUDA 13 / CUDA 12 / CPU auto-selection).
/// </summary>
public sealed class VoiceService : IDisposable
{
    private const int TargetSampleRate = 16000;
    private const int PreferredCaptureSampleRate = 48000;
    private const int BitsPerSample = 16;
    private const int Channels = 1;
    private const int ReleaseTailGraceMs = 150;
    private const int SilencePadSamples = TargetSampleRate / 4; // 250 ms leading & trailing pad
    private const double MinAudioSeconds = 0.25;

    public const string ModelLargeV3Turbo = "ggml-large-v3-turbo.bin";
    public const string ModelLargeV3TurboQ5 = "ggml-large-v3-turbo-q5_0.bin";
    public const string ModelSmallEn = "ggml-small.en.bin";
    public const string ModelBaseEn = "ggml-base.en.bin";

    /// <summary>
    /// whisper.cpp's measured peak VRAM for full fp16 large-v3-turbo is ~2.3 GB (OpenAI's ~6 GB
    /// figure is for PyTorch). 3800 MB (~4 GB) leaves generous headroom for 6 GB RTX 3060 laptops.
    /// </summary>
    public const long FullTurboMinVramMb = 3800;
    public const float MinSpeechPeakThreshold = 0.0055f; // ~ -45.2 dBFS; blocks accidental room-noise taps

    public static bool IsAboveSpeechSilenceFloor(float peakBeforeNorm) =>
        peakBeforeNorm >= MinSpeechPeakThreshold;
    public const long QuantizedTurboMinVramMb = 2200;

    private const int MaxDownloadAttempts = 3;
    private static readonly string[] ModelDownloadBases =
    [
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/",
        "https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/"
    ];

    private const string DesktopCommandPrompt =
        "Windows desktop voice command. Open, close, minimize, maximize, click, double click, right click, " +
        "scroll, type, search, organize the desktop icons, press play, press pause, pause Spotify, " +
        "switch window, terminal, Chrome, Discord, taskbar, settings.";

    private static readonly Regex BlankAudioRegex = new(
        @"\[(?:BLANK_AUDIO|SILENCE|MUSIC|APPLAUSE|NOISE)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    private readonly VoiceHardwareProfile _hardware;
    private readonly string _modelFileName;
    private readonly string _modelPath;
    private readonly HttpClient _httpClient;
    private readonly object _recordSync = new();
    private readonly SemaphoreSlim _modelInitLock = new(1, 1);

    private WaveInEvent? _waveIn;
    private MemoryStream? _pcmStream;
    private int _captureSampleRate = TargetSampleRate;
    private long _lastLevelEmitTickMs;
    private TaskCompletionSource<bool>? _recordingStoppedTcs;
    private WhisperFactory? _whisperFactory;
    private bool _disposed;

    public VoiceService(string? modelNameOrPath = null)
    {
        _hardware = DetectHardwareProfile();

        string trimmed = (modelNameOrPath ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            _modelFileName = _hardware.RecommendedModel;
            _modelPath = ResolveDefaultModelPath(_modelFileName);
        }
        else if (Path.IsPathRooted(trimmed))
        {
            _modelPath = trimmed;
            _modelFileName = Path.GetFileName(trimmed);
        }
        else
        {
            _modelFileName = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(_modelFileName))
            {
                _modelFileName = _hardware.RecommendedModel;
            }

            _modelPath = ResolveDefaultModelPath(_modelFileName);
        }

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SkydiveWin/1.0");
    }

    public string ModelPath => _modelPath;
    public string ModelFileName => _modelFileName;
    public string HardwareSummary => FormatHardwareSummary(_hardware, _modelFileName);

    public bool IsRecording
    {
        get
        {
            lock (_recordSync)
            {
                return _waveIn is not null;
            }
        }
    }

    public event Action<string>? LogMessage;
    public event Action<double>? InputLevelChanged;

    private static string ResolveDefaultModelPath(string modelFileName) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkydiveWin",
            "models",
            modelFileName);

    /// <summary>
    /// Starts capturing mono 16-bit PCM audio from the default Windows recording device into memory.
    /// Captures at 48 kHz when supported (falling back to 16 kHz) and resamples cleanly before Whisper.
    /// </summary>
    public bool StartRecording()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_recordSync)
        {
            if (_waveIn is not null)
            {
                return false;
            }

            if (WaveInEvent.DeviceCount <= 0)
            {
                throw new InvalidOperationException("No microphone recording device was found.");
            }

            // Prefer 48 kHz capture + high-quality WdlResamplingSampleProvider over WinMM's crude 16 kHz resampler.
            int[] candidateRates = [PreferredCaptureSampleRate, TargetSampleRate];
            Exception? lastStartError = null;

            foreach (int rate in candidateRates)
            {
                var pcmStream = new MemoryStream();
                var stoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var waveIn = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(rate, BitsPerSample, Channels),
                    BufferMilliseconds = 40
                };

                waveIn.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0)
                    {
                        return;
                    }

                    lock (_recordSync)
                    {
                        if (ReferenceEquals(_pcmStream, pcmStream))
                        {
                            pcmStream.Write(e.Buffer, 0, e.BytesRecorded);
                        }
                    }

                    EmitInputLevelThrottled(e.Buffer, e.BytesRecorded);
                };

                waveIn.RecordingStopped += (_, _) =>
                {
                    stoppedTcs.TrySetResult(true);
                };

                try
                {
                    waveIn.StartRecording();
                    _waveIn = waveIn;
                    _pcmStream = pcmStream;
                    _captureSampleRate = rate;
                    _recordingStoppedTcs = stoppedTcs;
                    return true;
                }
                catch (Exception ex)
                {
                    waveIn.Dispose();
                    pcmStream.Dispose();
                    lastStartError = ex;
                }
            }

            throw lastStartError ?? new InvalidOperationException("Unable to start microphone recording.");
        }
    }

    /// <summary>
    /// Aborts any active recording without transcribing.
    /// </summary>
    public void CancelRecording()
    {
        WaveInEvent? waveIn;
        MemoryStream? pcmStream;

        lock (_recordSync)
        {
            waveIn = _waveIn;
            pcmStream = _pcmStream;
            _waveIn = null;
            _pcmStream = null;
            _recordingStoppedTcs = null;
        }

        if (waveIn is not null)
        {
            try
            {
                waveIn.StopRecording();
            }
            catch
            {
                // Ignore stop failures during cancellation.
            }

            waveIn.Dispose();
        }

        pcmStream?.Dispose();
        InputLevelChanged?.Invoke(0.0);
    }

    /// <summary>
    /// Stops recording (after a brief tail grace period so final syllables aren't clipped),
    /// preprocesses audio to clean 16 kHz float samples, ensures the Whisper model is available,
    /// and transcribes locally.
    /// </summary>
    public async Task<string> StopRecordingAndTranscribeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Allow trailing audio tail to flush into the capture buffer before stopping so the final word isn't cut off.
        try
        {
            await Task.Delay(ReleaseTailGraceMs, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelRecording();
            throw;
        }

        WaveInEvent? waveIn;
        MemoryStream? pcmStream;
        TaskCompletionSource<bool>? stoppedTcs;
        int captureSampleRate;

        lock (_recordSync)
        {
            waveIn = _waveIn;
            pcmStream = _pcmStream;
            stoppedTcs = _recordingStoppedTcs;
            captureSampleRate = _captureSampleRate;
            _waveIn = null;
            _pcmStream = null;
            _recordingStoppedTcs = null;
        }

        if (waveIn is null || pcmStream is null)
        {
            return string.Empty;
        }

        byte[] pcmBytes;
        try
        {
            try
            {
                waveIn.StopRecording();
            }
            catch
            {
                // Device may already be stopped.
            }

            if (stoppedTcs is not null)
            {
                await Task.WhenAny(stoppedTcs.Task, Task.Delay(600, cancellationToken)).ConfigureAwait(false);
            }

            lock (_recordSync)
            {
                pcmBytes = pcmStream.ToArray();
            }
        }
        finally
        {
            waveIn.Dispose();
            pcmStream.Dispose();
            InputLevelChanged?.Invoke(0.0);
        }

        cancellationToken.ThrowIfCancellationRequested();

        double durationSec = pcmBytes.Length / (double)(captureSampleRate * (BitsPerSample / 8) * Channels);
        if (durationSec < MinAudioSeconds)
        {
            return string.Empty;
        }

        float[] samples = PreprocessAudioTo16kFloat(pcmBytes, captureSampleRate, out float peakBeforeNorm);
        if (!IsAboveSpeechSilenceFloor(peakBeforeNorm))
        {
            Log($"Audio too quiet (peak {LinearToDbfs(peakBeforeNorm):F1} dBFS); ignoring silence/noise.");
            return string.Empty;
        }

        Log($"Transcribing {durationSec:F1}s audio (peak {LinearToDbfs(peakBeforeNorm):F1} dBFS)...");

        var factory = await EnsureWhisperFactoryAsync(cancellationToken).ConfigureAwait(false);

        return await Task.Run(async () =>
        {
            using var processor = factory.CreateBuilder()
                .WithLanguage("en")
                .WithBeamSearchSamplingStrategy()
                .WithTemperature(0.0f)
                .WithNoContext()
                .WithPrompt(DesktopCommandPrompt)
                .WithThreads(_hardware.OptimalThreads)
                .Build();

            var sb = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(segment.Text))
                {
                    sb.Append(segment.Text);
                }
            }

            string cleaned = BlankAudioRegex.Replace(sb.ToString(), string.Empty);
            cleaned = WhitespaceRegex.Replace(cleaned, " ").Trim();
            return cleaned;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Converts captured 16-bit mono PCM to 16 kHz float samples using windowed-sinc resampling,
    /// removes DC offset + sub-80 Hz rumble, normalizes quiet mic levels safely, and pads
    /// leading/trailing silence so Whisper does not clip boundary words.
    /// </summary>
    private static float[] PreprocessAudioTo16kFloat(byte[] pcmBytes, int sourceSampleRate, out float peakBeforeNorm)
    {
        float[] resampled;
        if (sourceSampleRate == TargetSampleRate)
        {
            int count = pcmBytes.Length / 2;
            resampled = new float[count];
            for (int i = 0; i < count; i++)
            {
                short sample = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                resampled[i] = sample / 32768f;
            }
        }
        else
        {
            using var rawStream = new RawSourceWaveStream(
                new MemoryStream(pcmBytes, writable: false),
                new WaveFormat(sourceSampleRate, BitsPerSample, Channels));
            ISampleProvider sampleProvider = rawStream.ToSampleProvider();
            var resampler = new WdlResamplingSampleProvider(sampleProvider, TargetSampleRate);

            int estimatedCount = (int)Math.Ceiling(pcmBytes.Length / 2.0 * TargetSampleRate / sourceSampleRate) + 1024;
            var list = new List<float>(estimatedCount);
            var chunk = new float[4096];
            int read;
            while ((read = resampler.Read(chunk, 0, chunk.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    list.Add(chunk[i]);
                }
            }

            resampled = list.ToArray();
        }

        if (resampled.Length == 0)
        {
            peakBeforeNorm = 0f;
            return Array.Empty<float>();
        }

        // 1. Remove DC offset
        double mean = 0;
        for (int i = 0; i < resampled.Length; i++)
        {
            mean += resampled[i];
        }
        mean /= resampled.Length;

        // 2. Gentle 1st-order 80 Hz high-pass filter to reduce desk rumble / fan hum / music bass
        const float rc = 1.0f / (2.0f * MathF.PI * 80.0f);
        const float dt = 1.0f / TargetSampleRate;
        const float alpha = rc / (rc + dt);

        float prevIn = (float)(resampled[0] - mean);
        float prevOut = 0f;
        float peak = 0f;

        for (int i = 0; i < resampled.Length; i++)
        {
            float x = (float)(resampled[i] - mean);
            float y = alpha * (prevOut + x - prevIn);
            prevIn = x;
            prevOut = y;
            resampled[i] = y;

            float abs = MathF.Abs(y);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        peakBeforeNorm = peak;

        // 3. Peak-normalize quiet recordings up toward -3 dBFS (0.707), capped at 6x gain so silence stays quiet
        float gain = 1.0f;
        if (peak > 0.005f && peak < 0.65f)
        {
            gain = MathF.Min(0.707f / peak, 6.0f);
        }

        // 4. Pad 250 ms of silence at start and end so Whisper never drops boundary words
        var padded = new float[SilencePadSamples + resampled.Length + SilencePadSamples];
        for (int i = 0; i < resampled.Length; i++)
        {
            padded[SilencePadSamples + i] = Math.Clamp(resampled[i] * gain, -1.0f, 1.0f);
        }

        return padded;
    }

    private static double LinearToDbfs(float linear) =>
        linear <= 1e-6f ? -120.0 : 20.0 * Math.Log10(linear);

    private void EmitInputLevelThrottled(byte[] buffer, int bytesRecorded)
    {
        var handler = InputLevelChanged;
        if (handler is null || bytesRecorded < 2)
        {
            return;
        }

        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastLevelEmitTickMs);
        if (now - prev < 55)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastLevelEmitTickMs, now, prev) != prev)
        {
            return;
        }

        double sumSq = 0;
        int samples = bytesRecorded / 2;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
            double norm = s / 32768.0;
            sumSq += norm * norm;
        }

        double rms = Math.Sqrt(sumSq / Math.Max(1, samples));
        double dbfs = rms <= 1e-6 ? -60.0 : 20.0 * Math.Log10(rms);
        // Map [-50 dBFS .. -10 dBFS] smoothly into [0.0 .. 1.0]
        double level = Math.Clamp((dbfs + 50.0) / 40.0, 0.0, 1.0);
        handler(level);
    }

    private async Task<WhisperFactory> EnsureWhisperFactoryAsync(CancellationToken cancellationToken)
    {
        if (_whisperFactory is not null)
        {
            return _whisperFactory;
        }

        await _modelInitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_whisperFactory is not null)
            {
                return _whisperFactory;
            }

            await EnsureModelDownloadedAsync(cancellationToken).ConfigureAwait(false);

            ConfigureWhisperRuntimeOrder(_hardware);

            Log($"Loading Whisper model ({_modelFileName})...");
            var (gpuDevice, gpuDeviceName) = _hardware.UseGpu
                ? VulkanDeviceSelector.Resolve(RuntimeOptions.RuntimeLibraryOrder, _hardware.GpuName)
                : (0, null);
            if (gpuDeviceName is not null)
            {
                Log($"Vulkan GPU for voice: {gpuDeviceName} (device {gpuDevice}).");
            }
            _whisperFactory = CreateOptimizedFactory(_modelPath, _hardware, gpuDevice);
            string backend = RuntimeOptions.LoadedLibrary?.ToString() ?? "Unknown";
            string accel = _hardware.UseGpu
                ? (_hardware.UseFlashAttention ? "GPU + FlashAttention" : "GPU")
                : $"CPU ({_hardware.OptimalThreads} threads)";
            Log($"Whisper model ready ({_modelFileName}, backend: {backend}, {accel}).");
            return _whisperFactory;
        }
        finally
        {
            _modelInitLock.Release();
        }
    }

    private static void ConfigureWhisperRuntimeOrder(VoiceHardwareProfile hw)
    {
        RuntimeOptions.RuntimeLibraryOrder = BuildRuntimeLibraryOrder(
            hw.HasCuda13,
            hw.HasCuda12,
            hw.HasVulkan,
            hw.GpuVramMb);
    }

    public static List<RuntimeLibrary> BuildRuntimeLibraryOrder(
        bool hasCuda13,
        bool hasCuda12,
        bool hasVulkan,
        long gpuVramMb)
    {
        var order = new List<RuntimeLibrary>(5);
        if (hasCuda13)
        {
            order.Add(RuntimeLibrary.Cuda);
        }
        if (hasCuda12)
        {
            order.Add(RuntimeLibrary.Cuda12);
        }
        if (hasVulkan && gpuVramMb >= QuantizedTurboMinVramMb)
        {
            order.Add(RuntimeLibrary.Vulkan);
        }
        order.Add(RuntimeLibrary.Cpu);
        order.Add(RuntimeLibrary.CpuNoAvx);
        return order;
    }

    public static string SelectRecommendedModel(bool useGpu, long gpuVramMb, int logicalCores)
    {
        if (useGpu)
        {
            // whisper.cpp peak VRAM for full fp16 large-v3-turbo is ~2.3 GB; >= 3.8 GB (~4 GB)
            // runs full turbo smoothly on 6 GB RTX 3060 laptops and 10 GB RTX 3080 desktops.
            return gpuVramMb >= FullTurboMinVramMb
                ? ModelLargeV3Turbo
                : gpuVramMb >= QuantizedTurboMinVramMb
                    ? ModelLargeV3TurboQ5
                    : ModelSmallEn;
        }

        // CPU fallback: small.en on 8+ logical cores, base.en on smaller CPUs
        return logicalCores >= 8 ? ModelSmallEn : ModelBaseEn;
    }

    private static WhisperFactory CreateOptimizedFactory(string modelPath, VoiceHardwareProfile hw, int gpuDevice)
    {
        var options = new WhisperFactoryOptions
        {
            UseGpu = hw.UseGpu,
            GpuDevice = gpuDevice,
            UseFlashAttention = hw.UseFlashAttention
        };

        try
        {
            return WhisperFactory.FromPath(modelPath, options);
        }
        catch when (hw.UseGpu && hw.UseFlashAttention)
        {
            // Retry without FlashAttention if a specific GPU/driver/Vulkan backend rejects FA kernels.
            options.UseFlashAttention = false;
            return WhisperFactory.FromPath(modelPath, options);
        }
    }

    private static VoiceHardwareProfile DetectHardwareProfile()
    {
        int logicalCores = Math.Max(1, Environment.ProcessorCount);
        var (gpuName, gpuVramMb, isNvidia) = DetectBestDiscreteGpu();

        // Ensure installed CUDA Toolkit bin directories are discoverable even if missing from PATH.
        EnsureCudaToolkitDirsOnProcessPath();

        bool hasNvCuda = isNvidia && CanLoadNativeDll("nvcuda.dll");
        bool hasCuda13 = hasNvCuda
            && CanLoadNativeDll("cublas64_13.dll")
            && CanLoadNativeDll("cublasLt64_13.dll");
        bool hasCuda12 = hasNvCuda
            && CanLoadNativeDll("cudart64_12.dll")
            && CanLoadNativeDll("cublas64_12.dll")
            && CanLoadNativeDll("cublasLt64_12.dll");

        bool cudaReady = isNvidia && (hasCuda13 || hasCuda12);
        bool hasVulkan = gpuName is not null && gpuVramMb >= QuantizedTurboMinVramMb && CanLoadNativeDll("vulkan-1.dll");
        bool useGpu = cudaReady || hasVulkan;

        string recommendedModel = SelectRecommendedModel(useGpu, gpuVramMb, logicalCores);

        // On CPU, physical core count (~logical/2, capped at 8) avoids SMT thrashing in ggml.
        // On GPU, keep 2-4 host threads for audio preprocessing and lightweight CPU ops.
        int optimalThreads = useGpu
            ? Math.Clamp(logicalCores / 2, 2, 4)
            : Math.Clamp(logicalCores >= 8 ? logicalCores / 2 : logicalCores, 2, 8);

        return new VoiceHardwareProfile(
            GpuName: gpuName,
            GpuVramMb: gpuVramMb,
            IsNvidia: isNvidia,
            HasCuda13: hasCuda13,
            HasCuda12: hasCuda12,
            HasVulkan: hasVulkan,
            UseGpu: useGpu,
            UseFlashAttention: useGpu,
            LogicalCores: logicalCores,
            OptimalThreads: optimalThreads,
            RecommendedModel: recommendedModel);
    }

    private static void EnsureCudaToolkitDirsOnProcessPath()
    {
        try
        {
            var candidates = new List<string>();
            string? cudaEnv = Environment.GetEnvironmentVariable("CUDA_PATH");
            if (!string.IsNullOrWhiteSpace(cudaEnv))
            {
                candidates.Add(Path.Combine(cudaEnv, "bin", "x64"));
                candidates.Add(Path.Combine(cudaEnv, "bin"));
            }

            string toolkitRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA GPU Computing Toolkit",
                "CUDA");
            if (Directory.Exists(toolkitRoot))
            {
                foreach (string verDir in Directory.EnumerateDirectories(toolkitRoot, "v*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(Path.Combine(verDir, "bin", "x64"));
                    candidates.Add(Path.Combine(verDir, "bin"));
                }
            }

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var toPrepend = new List<string>();
            foreach (string binDir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Directory.Exists(binDir) && !currentPath.Contains(binDir, StringComparison.OrdinalIgnoreCase))
                {
                    toPrepend.Add(binDir);
                }
            }

            if (toPrepend.Count > 0)
            {
                Environment.SetEnvironmentVariable("PATH", string.Join(";", toPrepend) + ";" + currentPath);
            }
        }
        catch
        {
            // Best-effort discovery only.
        }
    }

    private static (string? Name, long VramMb, bool IsNvidia) DetectBestDiscreteGpu()
    {
        const string displayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        string? bestName = null;
        long bestVramMb = 0;
        bool bestIsNvidia = false;

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(displayClassKey);
            if (classKey is null)
            {
                return (null, 0, false);
            }

            foreach (string subKeyName in classKey.GetSubKeyNames())
            {
                if (subKeyName.Length != 4 || !subKeyName.All(char.IsDigit))
                {
                    continue;
                }

                try
                {
                    using var adapterKey = classKey.OpenSubKey(subKeyName);
                    if (adapterKey is null)
                    {
                        continue;
                    }

                    string? desc = adapterKey.GetValue("DriverDesc") as string;
                    string? provider = adapterKey.GetValue("ProviderName") as string;
                    bool isNvidia = (desc?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true)
                                 || (provider?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true);
                    bool isAmdOrArc = (desc?.Contains("Radeon", StringComparison.OrdinalIgnoreCase) == true)
                                   || (desc?.Contains("Intel(R) Arc", StringComparison.OrdinalIgnoreCase) == true);
                    if (!isNvidia && !isAmdOrArc)
                    {
                        continue;
                    }

                    long vramBytes = ReadRegistryBytes(adapterKey.GetValue("HardwareInformation.qwMemorySize"));
                    if (vramBytes <= 0)
                    {
                        vramBytes = ReadRegistryBytes(adapterKey.GetValue("HardwareInformation.MemorySize"));
                    }

                    long vramMb = vramBytes > 0 ? vramBytes / (1024L * 1024L) : 0;
                    // Prefer NVIDIA over non-NVIDIA, or higher VRAM within the same tier.
                    bool better = bestName is null
                               || (isNvidia && !bestIsNvidia)
                               || (isNvidia == bestIsNvidia && vramMb > bestVramMb);
                    if (better)
                    {
                        bestName = string.IsNullOrWhiteSpace(desc) ? (isNvidia ? "NVIDIA GPU" : "Discrete GPU") : desc.Trim();
                        bestVramMb = vramMb;
                        bestIsNvidia = isNvidia;
                    }
                }
                catch
                {
                    // Ignore unreadable subkey and continue scanning adapters.
                }
            }
        }
        catch
        {
            // Ignore registry access failures.
        }

        return (bestName, bestVramMb, bestIsNvidia);
    }

    private static long ReadRegistryBytes(object? value) => value switch
    {
        long l when l > 0 => l,
        ulong ul when ul > 0 => (long)Math.Min(ul, long.MaxValue),
        int i when i > 0 => i,
        uint ui when ui > 0 => ui,
        byte[] bytes when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
        byte[] bytes when bytes.Length >= 4 => BitConverter.ToUInt32(bytes, 0),
        _ => 0
    };

    private static bool CanLoadNativeDll(string dllName)
    {
        try
        {
            if (NativeLibrary.TryLoad(dllName, out IntPtr handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
        }
        catch
        {
            // Treat load failure as unavailable.
        }

        return false;
    }

    private static string FormatHardwareSummary(VoiceHardwareProfile hw, string activeModel)
    {
        if (hw.UseGpu && hw.GpuName is not null)
        {
            double vramGb = hw.GpuVramMb / 1024.0;
            if (hw.HasCuda13 || hw.HasCuda12)
            {
                string cudaTag = hw.HasCuda13 && hw.HasCuda12
                    ? "CUDA 13/12"
                    : hw.HasCuda13 ? "CUDA 13" : "CUDA 12";
                return $"{hw.GpuName} ({vramGb:F1} GB VRAM, {cudaTag}) -> {activeModel} [GPU + FlashAttention]";
            }

            string hint = hw.IsNvidia ? "Vulkan GPU · install CUDA Toolkit 12/13 for CUDA" : "Vulkan GPU";
            return $"{hw.GpuName} ({vramGb:F1} GB VRAM, {hint}) -> {activeModel} [GPU + FlashAttention]";
        }

        if (hw.GpuName is not null)
        {
            double vramGb = hw.GpuVramMb / 1024.0;
            return $"{hw.GpuName} ({vramGb:F1} GB VRAM, CUDA/Vulkan unavailable) · {hw.LogicalCores} CPU threads -> {activeModel} [CPU, {hw.OptimalThreads} threads]";
        }

        return $"CPU ({hw.LogicalCores} threads) -> {activeModel} [{hw.OptimalThreads} threads]";
    }

    private async Task EnsureModelDownloadedAsync(CancellationToken cancellationToken)
    {
        var existing = new FileInfo(_modelPath);
        if (existing.Exists && existing.Length > 0)
        {
            return;
        }

        string? directory = Path.GetDirectoryName(_modelPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = _modelPath + ".downloading";
        Log($"Whisper model missing — downloading {_modelFileName} to {_modelPath}...");

        Exception? lastError = null;
        foreach (string baseUrl in ModelDownloadBases)
        {
            string url = baseUrl + _modelFileName;
            for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await DownloadModelFromUrlAsync(url, tempPath, cancellationToken).ConfigureAwait(false);
                    File.Move(tempPath, _modelPath, overwrite: true);
                    var finalInfo = new FileInfo(_modelPath);
                    Log($"Whisper model download complete ({finalInfo.Length / (1024.0 * 1024.0):F1} MB).");
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    TryDeleteFile(tempPath);
                    lastError = ex;

                    if (attempt < MaxDownloadAttempts)
                    {
                        Log($"Model download attempt {attempt}/{MaxDownloadAttempts} failed ({ex.Message}); retrying...");
                        await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        Log($"Model download failed from {new Uri(url).Host} ({ex.Message}).");
                    }
                }
            }
        }

        throw new HttpRequestException(
            $"Failed to download {_modelFileName} after trying all sources: {lastError?.Message}",
            lastError);
    }

    private async Task DownloadModelFromUrlAsync(string url, string tempPath, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var fileStream = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        var buffer = new byte[81920];
        long downloaded = 0;
        int lastLoggedBucket = -1;
        long lastLogTick = Environment.TickCount64;

        while (true)
        {
            int read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            downloaded += read;

            if (totalBytes is > 0)
            {
                int pct = (int)(downloaded * 100 / totalBytes.Value);
                int bucket = pct / 10;
                if (bucket > lastLoggedBucket && pct < 100)
                {
                    lastLoggedBucket = bucket;
                    double dlMb = downloaded / (1024.0 * 1024.0);
                    double totMb = totalBytes.Value / (1024.0 * 1024.0);
                    Log($"Downloading {_modelFileName}: {pct}% ({dlMb:F1} / {totMb:F1} MB)");
                }
            }
            else
            {
                long now = Environment.TickCount64;
                if (now - lastLogTick >= 2000)
                {
                    lastLogTick = now;
                    double dlMb = downloaded / (1024.0 * 1024.0);
                    Log($"Downloading {_modelFileName}: {dlMb:F1} MB received...");
                }
            }
        }

        await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private void Log(string message) => LogMessage?.Invoke(message);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelRecording();
        _whisperFactory?.Dispose();
        _whisperFactory = null;
        _httpClient.Dispose();
        _modelInitLock.Dispose();
    }

    private sealed record VoiceHardwareProfile(
        string? GpuName,
        long GpuVramMb,
        bool IsNvidia,
        bool HasCuda13,
        bool HasCuda12,
        bool HasVulkan,
        bool UseGpu,
        bool UseFlashAttention,
        int LogicalCores,
        int OptimalThreads,
        string RecommendedModel);
}
