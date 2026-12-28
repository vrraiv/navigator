using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public enum WatcherPollOutcome
{
    Continue,
    Triggered,
    Expired
}

/// <summary>
/// Pure, unit-testable state machine for a single screen watcher instance.
/// </summary>
public sealed class ScreenWatcherState
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required ScreenWatchMode Mode { get; init; }
    public required IntPtr TargetWindowHandle { get; init; }
    public required string WindowTitle { get; init; }
    public string? Condition { get; init; }
    public bool VerifyWithAi { get; init; }
    public int? RelativeLeft { get; init; }
    public int? RelativeTop { get; init; }
    public int? RelativeWidth { get; init; }
    public int? RelativeHeight { get; init; }
    public double ChangeThreshold { get; init; } = 0.015;
    public double SettleThreshold { get; init; } = 0.0020;
    public int RequiredStableFrames { get; init; } = 3;
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }

    public byte[]? PreviousBgra { get; set; }
    public int PreviousWidth { get; set; }
    public int PreviousHeight { get; set; }
    public bool HasBaseline { get; set; }
    public int ConsecutiveStableFrames { get; set; }
    public bool PendingAiVerification { get; set; }
    public bool DisarmedUntilChange { get; set; }
    public bool PausedForSpendLimit { get; set; }
}

/// <summary>
/// Zero-token background screen watcher service driven by a single shared timer.
/// Uses Win32 PrintWindow (occlusion-proof), skips minimized/cloaked windows, filters blinking carets,
/// auto-pauses on SessionSwitch (lock/disconnect), enforces max duration expiry, and rate-limits
/// optional 1-turn tool-less AI verification checks to at most 1 call per minute.
/// </summary>
public sealed class ScreenWatcherService : IScreenWatcherService, IDisposable
{
    public const int MaxConcurrentWatchers = 4;
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan MinAiCheckInterval = TimeSpan.FromSeconds(60);

    private readonly object _sync = new();
    private readonly List<ScreenWatcherState> _watchers = new();
    private readonly ClaudeAgentClient? _claudeClient;
    private readonly AppSettings _settings;
    private readonly UserSettingsStore? _settingsStore;
    private readonly SpendLimitTracker? _spendTracker;
    private readonly IUsageLedger? _usageLedger;
    private readonly Func<string?> _apiKeyProvider;
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private PeriodicTimer? _sharedTimer;
    private Task? _pollLoopTask;
    private long _loopGeneration;
    private DateTimeOffset _lastAiCheckUtc = DateTimeOffset.MinValue;
    private volatile bool _sessionPaused;
    private bool _disposed;

    public int ActiveWatcherCount
    {
        get
        {
            lock (_sync)
            {
                return _watchers.Count;
            }
        }
    }

    public bool IsSessionPaused => _sessionPaused;

    public event Action<int>? ActiveWatcherCountChanged;
    public event Action<ScreenWatcherTriggerEvent>? WatcherTriggered;
    public event Action<string, string>? WatcherSpendLimitPaused;
    public event Action<WatcherUsageEvent>? WatcherUsageRecorded;
    public event Action<long, long, double>? WatcherUsageIncurred;

    public ScreenWatcherService(
        AppSettings settings,
        ClaudeAgentClient? claudeClient = null,
        Func<string?>? apiKeyProvider = null,
        TimeSpan? pollInterval = null,
        IUsageLedger? usageLedger = null,
        UserSettingsStore? settingsStore = null,
        SpendLimitTracker? spendTracker = null)
    {
        _settings = settings;
        _settingsStore = settingsStore;
        _spendTracker = spendTracker;
        _claudeClient = claudeClient;
        _apiKeyProvider = apiKeyProvider ?? AppSettings.ResolveAnthropicApiKey;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _usageLedger = usageLedger;

        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }
        catch
        {
            // Ignore in headless test hosts without SystemEvents window.
        }
    }

    public ScreenWatcherSummary StartWatcher(ScreenWatcherRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IntPtr rootHwnd = request.TargetWindowHandle != IntPtr.Zero
            ? NativeMethods.GetRootWindow(request.TargetWindowHandle)
            : IntPtr.Zero;

        if (rootHwnd == IntPtr.Zero || !NativeMethods.IsWindow(rootHwnd))
        {
            throw new InvalidOperationException("No valid target window was available to watch.");
        }

        string winTitle = NativeMethods.GetWindowTitle(rootHwnd);
        int? relLeft = null, relTop = null, relW = null, relH = null;
        if (request.RegionPhysicalLeft.HasValue
            && request.RegionPhysicalTop.HasValue
            && request.RegionPhysicalWidth is > 12
            && request.RegionPhysicalHeight is > 12
            && NativeMethods.GetWindowRect(rootHwnd, out var winRect))
        {
            relLeft = Math.Max(0, request.RegionPhysicalLeft.Value - winRect.Left);
            relTop = Math.Max(0, request.RegionPhysicalTop.Value - winRect.Top);
            relW = Math.Max(16, Math.Min(request.RegionPhysicalWidth.Value, Math.Max(16, winRect.Width - relLeft.Value)));
            relH = Math.Max(16, Math.Min(request.RegionPhysicalHeight.Value, Math.Max(16, winRect.Height - relTop.Value)));
        }

        string id = "watch-" + Guid.NewGuid().ToString("N")[..6];
        string title = ArtifactHtmlSandbox.SanitizeTitle(string.IsNullOrWhiteSpace(request.Title) ? "Screen Watcher" : request.Title);
        int maxMinutes = Math.Clamp(request.MaxDurationMinutes <= 0 ? 60 : request.MaxDurationMinutes, 1, 240);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        var state = new ScreenWatcherState
        {
            Id = id,
            Title = title,
            Mode = request.Mode,
            TargetWindowHandle = rootHwnd,
            WindowTitle = string.IsNullOrWhiteSpace(winTitle) ? "Window" : winTitle,
            Condition = string.IsNullOrWhiteSpace(request.Condition) ? null : request.Condition.Trim(),
            VerifyWithAi = request.VerifyWithAi && !string.IsNullOrWhiteSpace(request.Condition),
            RelativeLeft = relLeft,
            RelativeTop = relTop,
            RelativeWidth = relW,
            RelativeHeight = relH,
            ChangeThreshold = Math.Clamp(request.ChangeThreshold, 0.002, 0.5),
            SettleThreshold = Math.Clamp(request.SettleThreshold, 0.0005, 0.05),
            RequiredStableFrames = Math.Clamp(request.RequiredStableFrames, 2, 10),
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddMinutes(maxMinutes)
        };

        int count;
        List<ScreenWatcherState>? evicted = null;
        lock (_sync)
        {
            while (_watchers.Count >= MaxConcurrentWatchers)
            {
                evicted ??= new List<ScreenWatcherState>();
                evicted.Add(_watchers[0]);
                _watchers.RemoveAt(0);
            }

            _watchers.Add(state);
            count = _watchers.Count;
            EnsureSharedTimerStartedLocked();
        }

        if (evicted is not null)
        {
            foreach (var old in evicted)
            {
                WatcherTriggered?.Invoke(new ScreenWatcherTriggerEvent(
                    old.Id,
                    old.Title,
                    $"Stopped watching \"{old.Title}\" to make room for a new watcher.",
                    Expired: true,
                    WindowClosed: false));
            }
        }

        ActiveWatcherCountChanged?.Invoke(count);
        return ToSummary(state);
    }

    public int StopWatchers(string? id = null)
    {
        int removed;
        int remaining;
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                removed = _watchers.Count;
                _watchers.Clear();
            }
            else
            {
                string target = id.Trim();
                removed = _watchers.RemoveAll(w => w.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
            }

            remaining = _watchers.Count;
            if (remaining == 0)
            {
                StopSharedTimerLocked();
            }
        }

        if (removed > 0)
        {
            ActiveWatcherCountChanged?.Invoke(remaining);
        }

        return removed;
    }

    public IReadOnlyList<ScreenWatcherSummary> ListWatchers()
    {
        lock (_sync)
        {
            return _watchers.Select(ToSummary).ToList();
        }
    }

    /// <summary>
    /// Pure, unit-testable state machine step for evaluating a single polled diff against a watcher's rules.
    /// </summary>
    public static WatcherPollOutcome EvaluatePollFrame(
        ScreenWatcherState state,
        double diff,
        DateTimeOffset nowUtc)
    {
        if (nowUtc >= state.ExpiresAtUtc)
        {
            return WatcherPollOutcome.Expired;
        }

        if (!state.HasBaseline)
        {
            state.HasBaseline = true;
            state.ConsecutiveStableFrames = 0;
            return WatcherPollOutcome.Continue;
        }

        if (state.PendingAiVerification)
        {
            return WatcherPollOutcome.Triggered;
        }

        if (state.DisarmedUntilChange)
        {
            if (diff >= state.ChangeThreshold)
            {
                state.DisarmedUntilChange = false;
                state.ConsecutiveStableFrames = 0;
                if (state.Mode == ScreenWatchMode.Change)
                {
                    return WatcherPollOutcome.Triggered;
                }
            }

            return WatcherPollOutcome.Continue;
        }

        if (state.Mode == ScreenWatchMode.Change)
        {
            return diff >= state.ChangeThreshold
                ? WatcherPollOutcome.Triggered
                : WatcherPollOutcome.Continue;
        }

        // ScreenWatchMode.Settle: require N consecutive frames below settle threshold.
        if (diff <= state.SettleThreshold)
        {
            state.ConsecutiveStableFrames++;
            if (state.ConsecutiveStableFrames >= state.RequiredStableFrames)
            {
                return WatcherPollOutcome.Triggered;
            }
        }
        else
        {
            state.ConsecutiveStableFrames = 0;
        }

        return WatcherPollOutcome.Continue;
    }

    /// <summary>
    /// Detects uniform single-color PrintWindow buffers (e.g. solid black from DirectComposition/DRM apps)
    /// so unreadable captures are treated as capture failures rather than false stable frames.
    /// </summary>
    public static bool IsUniformColorBuffer(byte[] bgra, int width, int height)
    {
        int totalPixels = width * height;
        if (totalPixels <= 0 || bgra.Length < totalPixels * 4)
        {
            return true;
        }

        byte b0 = bgra[0];
        byte g0 = bgra[1];
        byte r0 = bgra[2];

        for (int p = 1; p < totalPixels; p++)
        {
            int o = p * 4;
            if (Math.Abs(bgra[o] - b0) > 4
                || Math.Abs(bgra[o + 1] - g0) > 4
                || Math.Abs(bgra[o + 2] - r0) > 4)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Pure, unit-testable caret-filtered pixel diff ratio in [0..1] for BGRA32 buffers.
    /// Rejects isolated narrow vertical 1-3px runs (blinking terminal/editor text carets) so idle
    /// cursors never cause false triggers.
    /// </summary>
    public static double ComputeCaretFilteredRegionDiff(byte[] prevBgra, byte[] currBgra, int width, int height)
    {
        int expectedBytes = width * height * 4;
        if (width <= 0 || height <= 0 || prevBgra.Length < expectedBytes || currBgra.Length < expectedBytes)
        {
            return 1.0;
        }

        var changedMask = new bool[width * height];
        int rawChanged = 0;
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            int delta = Math.Abs(prevBgra[o] - currBgra[o])
                      + Math.Abs(prevBgra[o + 1] - currBgra[o + 1])
                      + Math.Abs(prevBgra[o + 2] - currBgra[o + 2]);
            if (delta > 36)
            {
                changedMask[i] = true;
                rawChanged++;
            }
        }

        if (rawChanged == 0)
        {
            return 0.0;
        }

        // Filter out narrow isolated horizontal runs (<= 3px wide) that match blinking text carets.
        int filteredChanged = 0;
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * width;
            int x = 0;
            while (x < width)
            {
                if (!changedMask[rowStart + x])
                {
                    x++;
                    continue;
                }

                int runStart = x;
                while (x < width && changedMask[rowStart + x])
                {
                    x++;
                }

                int runLen = x - runStart;
                if (runLen > 3)
                {
                    filteredChanged += runLen;
                }
            }
        }

        return (double)filteredChanged / (width * height);
    }

    /// <summary>
    /// Thread-safe global rate limiter ensuring tool-less AI verification checks never exceed 1 call/minute.
    /// </summary>
    public bool TryAcquireAiCheckSlot(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (nowUtc - _lastAiCheckUtc < MinAiCheckInterval)
            {
                return false;
            }

            _lastAiCheckUtc = nowUtc;
            return true;
        }
    }

    public void SetSessionPausedForTest(bool paused) => _sessionPaused = paused;

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock
                     or SessionSwitchReason.ConsoleDisconnect
                     or SessionSwitchReason.RemoteDisconnect
                     or SessionSwitchReason.SessionLogoff)
        {
            _sessionPaused = true;
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock
                          or SessionSwitchReason.ConsoleConnect
                          or SessionSwitchReason.RemoteConnect)
        {
            _sessionPaused = false;
        }
    }

    private void EnsureSharedTimerStartedLocked()
    {
        if (_sharedTimer is not null || _disposed)
        {
            return;
        }

        long gen = ++_loopGeneration;
        var timer = new PeriodicTimer(_pollInterval);
        _sharedTimer = timer;
        _pollLoopTask = Task.Run(() => PollLoopAsync(timer, gen, _lifetimeCts.Token));
    }

    private void StopSharedTimerLocked()
    {
        _loopGeneration++;
        try
        {
            _sharedTimer?.Dispose();
        }
        catch
        {
            // Ignore timer disposal race.
        }
        _sharedTimer = null;
    }

    private async Task PollLoopAsync(PeriodicTimer timer, long myGeneration, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_sessionPaused || _disposed)
                {
                    continue;
                }

                List<ScreenWatcherState> snapshot;
                lock (_sync)
                {
                    if (_loopGeneration != myGeneration)
                    {
                        break;
                    }

                    if (_watchers.Count == 0)
                    {
                        StopSharedTimerLocked();
                        break;
                    }
                    snapshot = _watchers.ToList();
                }

                foreach (var watcher in snapshot)
                {
                    if (ct.IsCancellationRequested || _sessionPaused)
                    {
                        break;
                    }

                    try
                    {
                        await PollSingleWatcherAsync(watcher, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Isolate per-watcher unexpected errors so the shared polling loop stays alive.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Timer disposed when last watcher stopped.
        }
        finally
        {
            lock (_sync)
            {
                if (_loopGeneration == myGeneration && ReferenceEquals(_sharedTimer, timer))
                {
                    _sharedTimer = null;
                }
            }
            try
            {
                timer.Dispose();
            }
            catch
            {
                // Ignore double-dispose.
            }
        }
    }

    private async Task PollSingleWatcherAsync(ScreenWatcherState watcher, CancellationToken ct)
    {
        lock (_sync)
        {
            if (!_watchers.Contains(watcher))
            {
                return;
            }
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (!NativeMethods.IsWindow(watcher.TargetWindowHandle))
        {
            RemoveWatcherAndNotify(watcher, new ScreenWatcherTriggerEvent(
                watcher.Id,
                watcher.Title,
                $"Stopped watching \"{watcher.Title}\" because the window closed.",
                Expired: false,
                WindowClosed: true));
            return;
        }

        if (now >= watcher.ExpiresAtUtc)
        {
            RemoveWatcherAndNotify(watcher, new ScreenWatcherTriggerEvent(
                watcher.Id,
                watcher.Title,
                $"Watcher \"{watcher.Title}\" reached its time limit without triggering.",
                Expired: true,
                WindowClosed: false));
            return;
        }

        // Skip minimized, invisible, or DWM-cloaked windows without triggering false alarms.
        if (!NativeMethods.IsWindowVisible(watcher.TargetWindowHandle)
            || NativeMethods.IsIconic(watcher.TargetWindowHandle)
            || IsWindowCloaked(watcher.TargetWindowHandle))
        {
            return;
        }

        var captured = CaptureWindowRegionPrintWindow(watcher, maxLongEdge: 640);
        if (captured is null)
        {
            return;
        }

        var (bgra, w, h) = captured.Value;
        if (IsUniformColorBuffer(bgra, w, h))
        {
            // Allow Change-mode watchers on initially blank regions to establish a baseline,
            // while skipping subsequent uniform captures (DirectComposition/DRM black frames) so stability doesn't advance.
            if (!watcher.HasBaseline && watcher.Mode == ScreenWatchMode.Change)
            {
                watcher.PreviousBgra = bgra;
                watcher.PreviousWidth = w;
                watcher.PreviousHeight = h;
                watcher.HasBaseline = true;
            }
            return;
        }

        if (watcher.HasBaseline && watcher.PreviousBgra is not null && (watcher.PreviousWidth != w || watcher.PreviousHeight != h))
        {
            // Window was resized: update baseline and reset stability without treating resize as settled.
            watcher.PreviousBgra = bgra;
            watcher.PreviousWidth = w;
            watcher.PreviousHeight = h;
            watcher.ConsecutiveStableFrames = 0;
            return;
        }

        double diff = 0.0;
        if (watcher.HasBaseline && watcher.PreviousBgra is not null)
        {
            diff = ComputeCaretFilteredRegionDiff(watcher.PreviousBgra, bgra, w, h);
        }

        var outcome = EvaluatePollFrame(watcher, diff, now);
        watcher.PreviousBgra = bgra;
        watcher.PreviousWidth = w;
        watcher.PreviousHeight = h;

        if (outcome == WatcherPollOutcome.Expired)
        {
            RemoveWatcherAndNotify(watcher, new ScreenWatcherTriggerEvent(
                watcher.Id,
                watcher.Title,
                $"Watcher \"{watcher.Title}\" expired.",
                Expired: true,
                WindowClosed: false));
            return;
        }

        if (outcome != WatcherPollOutcome.Triggered)
        {
            return;
        }

        string summary = watcher.Mode == ScreenWatchMode.Settle
            ? $"\"{watcher.Title}\" has settled and finished updating."
            : $"Detected a change in \"{watcher.Title}\".";
        double costUsd = 0.0;
        bool isPriceKnown = true;

        if (watcher.VerifyWithAi && _claudeClient is not null && !string.IsNullOrWhiteSpace(watcher.Condition))
        {
            string? apiKey = _apiKeyProvider();
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                AppSettings activeSettings = _settingsStore?.ReloadFromDisk() ?? _settings;
                if (!CanRunAiVerificationUnderSpendLimit(watcher, activeSettings))
                {
                    // Keep the watcher armed with PendingAiVerification so it re-checks once spend resets/increases
                    // without burning the 1/min AI check slot or firing a false trigger.
                    return;
                }

                if (!TryAcquireAiCheckSlot(now))
                {
                    // Rate-limited (<60s since last AI check): retain pending verification so Change-mode triggers are never dropped.
                    watcher.PendingAiVerification = true;
                    return;
                }

                watcher.PendingAiVerification = false;
                try
                {
                    // Capture a higher-resolution region (up to 1568px) ONLY when running the AI check so 4K text stays legible.
                    var hiRes = CaptureWindowRegionPrintWindow(watcher, maxLongEdge: 1568);
                    var (aiBgra, aiW, aiH) = hiRes is { } hr && !IsUniformColorBuffer(hr.Bgra, hr.Width, hr.Height)
                        ? hr
                        : (bgra, w, h);

                    byte[] jpeg = ScreenCaptureService.EncodeJpegFromBgra(aiBgra, aiW, aiH, quality: 78);
                    string b64 = Convert.ToBase64String(jpeg);
                    string verifyModel = string.IsNullOrWhiteSpace(activeSettings.WatcherVerifyModel)
                        ? "claude-haiku-5-5"
                        : activeSettings.WatcherVerifyModel;

                    var aiRes = await _claudeClient.SendToollessWatcherCheckAsync(
                        apiKey,
                        verifyModel,
                        b64,
                        watcher.Title,
                        watcher.Condition,
                        ct);

                    CostEstimate estimate = RecordWatcherCheckUsage(verifyModel, aiRes);
                    costUsd = estimate.EffectiveCostUsd;
                    isPriceKnown = estimate.IsPriceKnown;

                    if (!aiRes.Triggered)
                    {
                        // Condition not yet satisfied: disarm until pixels actually change again so identical frames are never re-billed.
                        watcher.ConsecutiveStableFrames = 0;
                        watcher.DisarmedUntilChange = true;
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(aiRes.Summary))
                    {
                        summary = aiRes.Summary;
                    }
                }
                catch
                {
                    // Fall back to pixel-change notification if API check fails transiently.
                }
            }
        }

        try
        {
            SystemSounds.Asterisk.Play();
        }
        catch
        {
            // Ignore audio device errors.
        }

        RemoveWatcherAndNotify(watcher, new ScreenWatcherTriggerEvent(
            watcher.Id,
            watcher.Title,
            summary,
            Expired: false,
            WindowClosed: false,
            CostUsd: costUsd,
            IsPriceKnown: isPriceKnown));
    }

    /// <summary>
    /// Checks whether an AI-verified watcher may issue its API check under current session/daily limits.
    /// When capped, keeps the watcher armed with PendingAiVerification (emitting a single pause notice) so it
    /// re-checks automatically once spend resets or increases, even if the screen stays still.
    /// </summary>
    public bool CanRunAiVerificationUnderSpendLimit(ScreenWatcherState watcher, AppSettings? settingsOverride = null)
    {
        AppSettings activeSettings = settingsOverride ?? _settingsStore?.Current ?? _settings;
        SpendLimitCheckResult? limitCheck = _spendTracker?.CheckWatcherLimits(activeSettings);
        if (limitCheck is { IsExceeded: true })
        {
            watcher.PendingAiVerification = true;
            if (!watcher.PausedForSpendLimit)
            {
                watcher.PausedForSpendLimit = true;
                WatcherSpendLimitPaused?.Invoke(
                    watcher.Title,
                    $"Paused AI check for \"{watcher.Title}\" — {limitCheck.UserMessage}");
            }

            return false;
        }

        watcher.PausedForSpendLimit = false;
        return true;
    }

    /// <summary>
    /// Prices a watcher verification call through the same ModelPricing path as AgentController,
    /// writes one ledger line (source = "watcher"), updates the shared SpendLimitTracker, and raises usage notifications.
    /// </summary>
    public CostEstimate RecordWatcherCheckUsage(string requestedModel, WatcherAiCheckResult aiRes)
    {
        AppSettings activeSettings = _settingsStore?.Current ?? _settings;
        CostEstimate estimate = activeSettings.EstimateCostForModel(
            requestedModel,
            aiRes.InputTokens,
            aiRes.OutputTokens,
            aiRes.CacheCreationInputTokens,
            aiRes.CacheReadInputTokens,
            responseModelId: aiRes.ResponseModel);

        _spendTracker?.RecordSpend(estimate.EffectiveCostUsd);

        _usageLedger?.Append(UsageLedgerEntry.FromEstimate(
            DateTimeOffset.UtcNow,
            UsageRequestSource.Watcher,
            estimate,
            aiRes.InputTokens,
            aiRes.CacheCreationInputTokens,
            aiRes.CacheReadInputTokens,
            aiRes.OutputTokens,
            interrupted: false));

        WatcherUsageRecorded?.Invoke(new WatcherUsageEvent(
            aiRes.InputTokens,
            aiRes.OutputTokens,
            aiRes.CacheCreationInputTokens,
            aiRes.CacheReadInputTokens,
            estimate));
        WatcherUsageIncurred?.Invoke(aiRes.InputTokens, aiRes.OutputTokens, estimate.EffectiveCostUsd);
        return estimate;
    }

    private void RemoveWatcherAndNotify(ScreenWatcherState watcher, ScreenWatcherTriggerEvent evt)
    {
        int remaining;
        bool removed;
        lock (_sync)
        {
            removed = _watchers.Remove(watcher);
            remaining = _watchers.Count;
            if (remaining == 0)
            {
                StopSharedTimerLocked();
            }
        }

        if (removed)
        {
            ActiveWatcherCountChanged?.Invoke(remaining);
            WatcherTriggered?.Invoke(evt);
        }
    }

    private static bool IsWindowCloaked(IntPtr hwnd) =>
        NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
        && cloaked != 0;

    /// <summary>
    /// Captures a window (or window-relative sub-region) via Win32 PrintWindow (PW_RENDERFULLCONTENT)
    /// so overlapping windows do not occlude watched content, downscaling to <= maxLongEdge px.
    /// </summary>
    private static (byte[] Bgra, int Width, int Height)? CaptureWindowRegionPrintWindow(
        ScreenWatcherState watcher,
        int maxLongEdge = 640)
    {
        if (!NativeMethods.GetWindowRect(watcher.TargetWindowHandle, out var winRect))
        {
            return null;
        }

        int fullW = winRect.Width;
        int fullH = winRect.Height;
        if (fullW < 16 || fullH < 16 || fullW > 8192 || fullH > 8192)
        {
            return null;
        }

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        IntPtr fullMemDc = IntPtr.Zero;
        IntPtr fullBmp = IntPtr.Zero;
        IntPtr prevFullObj = IntPtr.Zero;
        IntPtr cropMemDc = IntPtr.Zero;
        IntPtr cropDib = IntPtr.Zero;
        IntPtr prevCropObj = IntPtr.Zero;

        try
        {
            fullMemDc = NativeMethods.CreateCompatibleDC(screenDc);
            fullBmp = NativeMethods.CreateCompatibleBitmap(screenDc, fullW, fullH);
            prevFullObj = NativeMethods.SelectObject(fullMemDc, fullBmp);

            bool ok = NativeMethods.PrintWindow(watcher.TargetWindowHandle, fullMemDc, NativeMethods.PW_RENDERFULLCONTENT);
            if (!ok)
            {
                ok = NativeMethods.PrintWindow(watcher.TargetWindowHandle, fullMemDc, 0);
            }

            if (!ok)
            {
                return null;
            }

            int srcX = watcher.RelativeLeft.HasValue ? Math.Clamp(watcher.RelativeLeft.Value, 0, Math.Max(0, fullW - 16)) : 0;
            int srcY = watcher.RelativeTop.HasValue ? Math.Clamp(watcher.RelativeTop.Value, 0, Math.Max(0, fullH - 16)) : 0;
            int srcW = watcher.RelativeWidth.HasValue ? Math.Clamp(watcher.RelativeWidth.Value, 16, Math.Max(16, fullW - srcX)) : fullW;
            int srcH = watcher.RelativeHeight.HasValue ? Math.Clamp(watcher.RelativeHeight.Value, 16, Math.Max(16, fullH - srcY)) : fullH;

            // Downscale to <= maxLongEdge px long edge (640px for fast local diffing, up to 1568px for AI checks).
            int dstW = srcW;
            int dstH = srcH;
            int maxDim = Math.Max(srcW, srcH);
            if (maxDim > maxLongEdge)
            {
                double scale = (double)maxLongEdge / maxDim;
                dstW = Math.Max(16, (int)Math.Round(srcW * scale));
                dstH = Math.Max(16, (int)Math.Round(srcH * scale));
            }

            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = dstW,
                    biHeight = -dstH, // top-down BGRA
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB
                }
            };

            cropMemDc = NativeMethods.CreateCompatibleDC(screenDc);
            cropDib = NativeMethods.CreateDIBSection(cropMemDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (cropDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                return null;
            }

            prevCropObj = NativeMethods.SelectObject(cropMemDc, cropDib);
            NativeMethods.SetStretchBltMode(cropMemDc, NativeMethods.HALFTONE);
            NativeMethods.StretchBlt(
                cropMemDc, 0, 0, dstW, dstH,
                fullMemDc, srcX, srcY, srcW, srcH,
                NativeMethods.SRCCOPY);

            byte[] bgra = new byte[dstW * dstH * 4];
            Marshal.Copy(bitsPtr, bgra, 0, bgra.Length);
            return (bgra, dstW, dstH);
        }
        finally
        {
            if (prevCropObj != IntPtr.Zero && cropMemDc != IntPtr.Zero) NativeMethods.SelectObject(cropMemDc, prevCropObj);
            if (cropDib != IntPtr.Zero) NativeMethods.DeleteObject(cropDib);
            if (cropMemDc != IntPtr.Zero) NativeMethods.DeleteDC(cropMemDc);
            if (prevFullObj != IntPtr.Zero && fullMemDc != IntPtr.Zero) NativeMethods.SelectObject(fullMemDc, prevFullObj);
            if (fullBmp != IntPtr.Zero) NativeMethods.DeleteObject(fullBmp);
            if (fullMemDc != IntPtr.Zero) NativeMethods.DeleteDC(fullMemDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static ScreenWatcherSummary ToSummary(ScreenWatcherState s) =>
        new(s.Id, s.Title, s.Mode, s.WindowTitle, s.Condition, s.CreatedAtUtc, s.ExpiresAtUtc);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }
        catch
        {
            // Ignore.
        }

        _lifetimeCts.Cancel();
        lock (_sync)
        {
            _watchers.Clear();
            StopSharedTimerLocked();
        }
        _lifetimeCts.Dispose();
    }
}
