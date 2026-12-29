using System.IO;
using System.Text.Json;

namespace SkydiveWin.Models;

public sealed class AppSettings
{
    public string Model { get; set; } = "claude-haiku-5-5";
    public string WatcherVerifyModel { get; set; } = "claude-haiku-5-5";
    public bool EnableModelEscalation { get; set; } = true;
    public string EscalationModel { get; set; } = "claude-sonnet-5-6";
    public int EscalationFailureThreshold { get; set; } = 3;
    public bool AskBeforeEscalating { get; set; } = true;
    public string Effort { get; set; } = "medium";
    public int MaxTurns { get; set; } = 35;
    public double MaxCostUsd { get; set; } = 1.00;
    public double MaxSessionCostUsd { get; set; } = 3.00;
    public double MaxDailyCostUsd { get; set; } = 5.00;
    public int OverlayPreviewDelayMs { get; set; } = 300;
    public int SettleDelayMs { get; set; } = 350;
    public int MaxSettleWaitMs { get; set; } = 2400;
    public int MaxUiElements { get; set; } = 75;
    public int JpegQuality { get; set; } = 78;
    public int CaptureMaxLongEdge { get; set; } = 1568;
    public double SkipScreenshotDiffThreshold { get; set; } = 0.0015;
    public int PowerShellMaxOutputChars { get; set; } = 12000;
    public int ApprovalTimeoutSeconds { get; set; } = 0;
    public int SendGuardTimeoutSeconds { get; set; } = 180;
    public bool AutoZoomUngroundedClicks { get; set; } = true;
    public bool EnableDriftGuard { get; set; } = true;
    public string PushToTalkHotkey { get; set; } = "RightAlt";
    public string ToggleWindowHotkey { get; set; } = "Ctrl+Alt+Space";
    public string RegionSelectHotkey { get; set; } = "Ctrl+Alt+S";
    public string ClearAnnotationsHotkey { get; set; } = "Ctrl+Shift+C";
    public string WhisperModel { get; set; } = "auto";
    public bool ConfirmVoiceBeforeSend { get; set; } = false;
    public bool SmoothCursorGlide { get; set; } = true;
    public int CursorGlideMs { get; set; } = 110;
    public bool GateMessagingSend { get; set; } = true;
    public bool GateConsequentialClicks { get; set; } = true;
    public bool StartMinimizedToTray { get; set; } = false;
    public int ThreadIdleResetMinutes { get; set; } = 15;
    public int StreamIdleTimeoutSeconds { get; set; } = 90;
    public double? InputCostPerMillionTokens { get; set; }
    public double? OutputCostPerMillionTokens { get; set; }
    public double? CacheWriteCostPerMillionTokens { get; set; }
    public double? CacheReadCostPerMillionTokens { get; set; }

    public static AppSettings Load()
    {
        return LoadFromBasePath(ResolveBaseSettingsPath());
    }

    public static string? ResolveBaseSettingsPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "SkydiveWin", "appsettings.json")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static AppSettings LoadFromBasePath(string? baseSettingsPath)
    {
        var settings = new AppSettings();
        if (!string.IsNullOrWhiteSpace(baseSettingsPath) && File.Exists(baseSettingsPath))
        {
            try
            {
                string json = File.ReadAllText(baseSettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (loaded is not null)
                {
                    settings = loaded;
                }
            }
            catch
            {
                // Fall back to defaults if local appsettings.json is malformed.
            }
        }

        settings.SanitizeInPlace();
        return settings;
    }

    public void SanitizeInPlace()
    {
        if (string.IsNullOrWhiteSpace(Model))
        {
            Model = "claude-haiku-5-5";
        }
        else
        {
            Model = Model.Trim();
        }

        if (string.IsNullOrWhiteSpace(WatcherVerifyModel))
        {
            WatcherVerifyModel = "claude-haiku-5-5";
        }
        else
        {
            WatcherVerifyModel = WatcherVerifyModel.Trim();
        }

        if (string.IsNullOrWhiteSpace(EscalationModel))
        {
            EscalationModel = "claude-sonnet-5-6";
        }
        else
        {
            EscalationModel = EscalationModel.Trim();
        }

        EscalationFailureThreshold = Math.Clamp(
            EscalationFailureThreshold <= 0 ? 3 : EscalationFailureThreshold,
            2,
            10);

        MaxTurns = MaxTurns <= 0 ? 35 : Math.Clamp(MaxTurns, 1, 200);
        MaxCostUsd = !double.IsFinite(MaxCostUsd) || MaxCostUsd <= 0
            ? 1.00
            : Math.Clamp(MaxCostUsd, 0.01, 50.00);
        MaxSessionCostUsd = !double.IsFinite(MaxSessionCostUsd) || MaxSessionCostUsd <= 0
            ? 3.00
            : Math.Clamp(MaxSessionCostUsd, 0.01, 100.00);
        MaxDailyCostUsd = !double.IsFinite(MaxDailyCostUsd) || MaxDailyCostUsd <= 0
            ? 5.00
            : Math.Clamp(MaxDailyCostUsd, 0.01, 250.00);

        OverlayPreviewDelayMs = OverlayPreviewDelayMs <= 0
            ? 300
            : Math.Clamp(OverlayPreviewDelayMs, 50, 2000);
        SettleDelayMs = SettleDelayMs <= 0
            ? 350
            : Math.Clamp(SettleDelayMs, 50, 3000);
        MaxSettleWaitMs = MaxSettleWaitMs <= 0
            ? 2400
            : Math.Clamp(MaxSettleWaitMs, 400, 10000);
        MaxUiElements = MaxUiElements <= 0
            ? 75
            : Math.Clamp(MaxUiElements, 15, 200);
        JpegQuality = Math.Clamp(JpegQuality, 30, 95);
        CaptureMaxLongEdge = Math.Clamp(CaptureMaxLongEdge, 960, 1568);
        SkipScreenshotDiffThreshold = !double.IsFinite(SkipScreenshotDiffThreshold)
            ? 0.0015
            : Math.Clamp(SkipScreenshotDiffThreshold, 0.0, 0.05);
        PowerShellMaxOutputChars = Math.Clamp(PowerShellMaxOutputChars, 2000, 24000);
        ApprovalTimeoutSeconds = ApprovalTimeoutSeconds <= 0
            ? 0
            : Math.Clamp(ApprovalTimeoutSeconds, 10, 600);
        SendGuardTimeoutSeconds = SendGuardTimeoutSeconds <= 0
            ? 0
            : Math.Clamp(SendGuardTimeoutSeconds, 10, 600);
        CursorGlideMs = Math.Clamp(CursorGlideMs, 40, 300);
        ThreadIdleResetMinutes = Math.Clamp(ThreadIdleResetMinutes <= 0 ? 15 : ThreadIdleResetMinutes, 1, 120);
        StreamIdleTimeoutSeconds = Math.Clamp(StreamIdleTimeoutSeconds <= 0 ? 90 : StreamIdleTimeoutSeconds, 15, 300);
        InputCostPerMillionTokens = SanitizeRateOverride(InputCostPerMillionTokens);
        OutputCostPerMillionTokens = SanitizeRateOverride(OutputCostPerMillionTokens);
        CacheWriteCostPerMillionTokens = SanitizeRateOverride(CacheWriteCostPerMillionTokens);
        CacheReadCostPerMillionTokens = SanitizeRateOverride(CacheReadCostPerMillionTokens);
        Effort = NormalizeEffort(Effort);
        if (string.IsNullOrWhiteSpace(PushToTalkHotkey)
            || !SkydiveWin.Services.KillSwitchService.TryResolveVirtualKey(PushToTalkHotkey, out uint pttVk))
        {
            PushToTalkHotkey = "RightAlt";
            SkydiveWin.Services.KillSwitchService.TryResolveVirtualKey(PushToTalkHotkey, out pttVk);
        }
        else
        {
            PushToTalkHotkey = PushToTalkHotkey.Trim();
        }

        ToggleWindowHotkey = SanitizeChordHotkey(
            ToggleWindowHotkey,
            defaultPrimary: "Ctrl+Alt+Space",
            defaultFallback: "Ctrl+Alt+N",
            PushToTalkHotkey,
            pttVk,
            usedNormalizedChords: null);

        var usedChords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            SkydiveWin.Services.CommandSurfacePolicy.NormalizeChord(ToggleWindowHotkey)
        };

        RegionSelectHotkey = SanitizeChordHotkey(
            RegionSelectHotkey,
            defaultPrimary: "Ctrl+Alt+S",
            defaultFallback: "Ctrl+Alt+R",
            PushToTalkHotkey,
            pttVk,
            usedChords);
        usedChords.Add(SkydiveWin.Services.CommandSurfacePolicy.NormalizeChord(RegionSelectHotkey));

        ClearAnnotationsHotkey = SanitizeChordHotkey(
            ClearAnnotationsHotkey,
            defaultPrimary: "Ctrl+Shift+C",
            defaultFallback: "Ctrl+Shift+X",
            PushToTalkHotkey,
            pttVk,
            usedChords);

        if (string.IsNullOrWhiteSpace(WhisperModel))
        {
            WhisperModel = "auto";
        }
    }

    private static string SanitizeChordHotkey(
        string? configured,
        string defaultPrimary,
        string defaultFallback,
        string pushToTalkHotkey,
        uint pushToTalkVk,
        HashSet<string>? usedNormalizedChords)
    {
        foreach (string? candidate in new[] { configured, defaultPrimary, defaultFallback })
        {
            if (SkydiveWin.Services.SettingsFormState.TryValidateChord(
                    candidate,
                    "Shortcut",
                    pushToTalkHotkey,
                    pushToTalkVk,
                    out string canonical,
                    out _)
                && (usedNormalizedChords is null
                    || !usedNormalizedChords.Contains(SkydiveWin.Services.CommandSurfacePolicy.NormalizeChord(canonical))))
            {
                return canonical;
            }
        }

        return defaultPrimary;
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public static string? ResolveAnthropicApiKey()
    {
        var key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(key))
        {
            return key.Trim();
        }

        key = TryReadDotEnvValue("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY", EnvironmentVariableTarget.User);
        if (!string.IsNullOrWhiteSpace(key))
        {
            return key.Trim();
        }

        key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY", EnvironmentVariableTarget.Machine);
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    private static string? TryReadDotEnvValue(string targetKey)
    {
        var roots = new[]
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Navigator")
        };

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string startDir in roots)
        {
            if (string.IsNullOrWhiteSpace(startDir))
            {
                continue;
            }

            DirectoryInfo? dir = new(startDir);
            for (int depth = 0; dir is not null && depth < 6; depth++, dir = dir.Parent)
            {
                string envPath = Path.Combine(dir.FullName, ".env");
                if (!visited.Add(envPath) || !File.Exists(envPath))
                {
                    continue;
                }

                try
                {
                    foreach (string rawLine in File.ReadLines(envPath))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith('#'))
                        {
                            continue;
                        }

                        if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                        {
                            line = line[7..].Trim();
                        }

                        int eq = line.IndexOf('=');
                        if (eq <= 0)
                        {
                            continue;
                        }

                        string k = line[..eq].Trim();
                        if (!k.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string val = line[(eq + 1)..].Trim();
                        if (val.Length >= 2 &&
                            ((val.StartsWith('"') && val.EndsWith('"')) ||
                             (val.StartsWith('\'') && val.EndsWith('\''))))
                        {
                            val = val[1..^1].Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            return val;
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable .env candidate and continue searching.
                }
            }
        }

        return null;
    }

    public SkydiveWin.Services.CostEstimate EstimateCostForModel(
        string? requestedModelId,
        long inputTokens,
        long outputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        string? responseModelId = null)
    {
        string requested = string.IsNullOrWhiteSpace(requestedModelId)
            ? (Model ?? string.Empty)
            : requestedModelId.Trim();
        string? echoed = string.IsNullOrWhiteSpace(responseModelId)
            ? null
            : responseModelId.Trim();
        bool isPrimaryModel = SkydiveWin.Services.ModelPricing.IsSameConfiguredModel(requested, Model);
        var overrides = SkydiveWin.Services.ModelPriceOverrides.CreateSanitized(
            InputCostPerMillionTokens,
            CacheWriteCostPerMillionTokens,
            CacheReadCostPerMillionTokens,
            OutputCostPerMillionTokens);

        return SkydiveWin.Services.ModelPricing.Estimate(
            modelId: echoed ?? requested,
            inputTokens: inputTokens,
            outputTokens: outputTokens,
            cacheWriteTokens: cacheWriteTokens,
            cacheReadTokens: cacheReadTokens,
            overrides: overrides,
            overridesApply: isPrimaryModel,
            fallbackModelId: requested);
    }

    public double EstimateCostUsd(long inputTokens, long outputTokens, long cacheWriteTokens, long cacheReadTokens) =>
        EstimateCostUsdForModel(Model, inputTokens, outputTokens, cacheWriteTokens, cacheReadTokens);

    public double EstimateCostUsdForModel(
        string? modelId,
        long inputTokens,
        long outputTokens,
        long cacheWriteTokens,
        long cacheReadTokens) =>
        EstimateCostForModel(modelId, inputTokens, outputTokens, cacheWriteTokens, cacheReadTokens).EffectiveCostUsd;

    private static double? SanitizeRateOverride(double? value) =>
        value.HasValue && double.IsFinite(value.Value) && value.Value >= 0.0
            ? value.Value
            : null;

    private static string NormalizeEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string norm = value.Trim().ToLowerInvariant();
        return norm is "low" or "medium" or "high" ? norm : "medium";
    }
}
