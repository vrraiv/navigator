using System.IO;
using System.Text.Json;

namespace SkydiveWin.Models;

public sealed class AppSettings
{
    public string Model { get; set; } = "claude-haiku-5-5";
    public string WatcherVerifyModel { get; set; } = "claude-haiku-5-5";
    public bool EnableModelEscalation { get; set; } = true;
    public string EscalationModel { get; set; } = "claude-sonnet-4-6";
    public int EscalationFailureThreshold { get; set; } = 3;
    public bool AskBeforeEscalating { get; set; } = true;
    public string Effort { get; set; } = "medium";
    public int MaxTurns { get; set; } = 35;
    public double MaxCostUsd { get; set; } = 1.00;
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
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "SkydiveWin", "appsettings.json")
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.Model))
                    {
                        loaded.Model = "claude-haiku-5-5";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.WatcherVerifyModel))
                    {
                        loaded.WatcherVerifyModel = "claude-haiku-5-5";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.EscalationModel))
                    {
                        loaded.EscalationModel = "claude-sonnet-4-6";
                    }

                    loaded.EscalationFailureThreshold = Math.Clamp(
                        loaded.EscalationFailureThreshold <= 0 ? 3 : loaded.EscalationFailureThreshold,
                        2,
                        10);

                    if (loaded.MaxTurns <= 0)
                    {
                        loaded.MaxTurns = 35;
                    }

                    if (loaded.MaxCostUsd <= 0)
                    {
                        loaded.MaxCostUsd = 1.00;
                    }

                    loaded.MaxSettleWaitMs = loaded.MaxSettleWaitMs <= 0
                        ? 2400
                        : Math.Clamp(loaded.MaxSettleWaitMs, 400, 10000);
                    loaded.JpegQuality = Math.Clamp(loaded.JpegQuality, 30, 95);
                    loaded.CaptureMaxLongEdge = Math.Clamp(loaded.CaptureMaxLongEdge, 960, 1568);
                    loaded.SkipScreenshotDiffThreshold = Math.Clamp(loaded.SkipScreenshotDiffThreshold, 0.0, 0.05);
                    loaded.PowerShellMaxOutputChars = Math.Clamp(loaded.PowerShellMaxOutputChars, 2000, 24000);
                    loaded.ApprovalTimeoutSeconds = loaded.ApprovalTimeoutSeconds <= 0
                        ? 0
                        : Math.Clamp(loaded.ApprovalTimeoutSeconds, 10, 600);
                    loaded.SendGuardTimeoutSeconds = loaded.SendGuardTimeoutSeconds <= 0
                        ? 0
                        : Math.Clamp(loaded.SendGuardTimeoutSeconds, 10, 600);
                    loaded.CursorGlideMs = Math.Clamp(loaded.CursorGlideMs, 40, 300);
                    loaded.ThreadIdleResetMinutes = Math.Clamp(loaded.ThreadIdleResetMinutes <= 0 ? 15 : loaded.ThreadIdleResetMinutes, 1, 120);
                    loaded.StreamIdleTimeoutSeconds = Math.Clamp(loaded.StreamIdleTimeoutSeconds <= 0 ? 90 : loaded.StreamIdleTimeoutSeconds, 15, 300);
                    loaded.Effort = NormalizeEffort(loaded.Effort);
                    if (string.IsNullOrWhiteSpace(loaded.PushToTalkHotkey))
                    {
                        loaded.PushToTalkHotkey = "RightAlt";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.ToggleWindowHotkey))
                    {
                        loaded.ToggleWindowHotkey = "Ctrl+Alt+Space";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.RegionSelectHotkey))
                    {
                        loaded.RegionSelectHotkey = "Ctrl+Alt+S";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.ClearAnnotationsHotkey))
                    {
                        loaded.ClearAnnotationsHotkey = "Ctrl+Shift+C";
                    }

                    if (string.IsNullOrWhiteSpace(loaded.WhisperModel))
                    {
                        loaded.WhisperModel = "auto";
                    }

                    return loaded;
                }
            }
            catch
            {
                // Fall back to defaults if local appsettings.json is malformed.
            }
        }

        return new AppSettings();
    }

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

    public double EstimateCostUsd(long inputTokens, long outputTokens, long cacheWriteTokens, long cacheReadTokens) =>
        EstimateCostUsdForModel(Model, inputTokens, outputTokens, cacheWriteTokens, cacheReadTokens);

    public double EstimateCostUsdForModel(
        string? modelId,
        long inputTokens,
        long outputTokens,
        long cacheWriteTokens,
        long cacheReadTokens)
    {
        var (inRate, outRate, writeRate, readRate) = GetRatesPerMillion(modelId);
        return (inputTokens * inRate
              + outputTokens * outRate
              + cacheWriteTokens * writeRate
              + cacheReadTokens * readRate) / 1_000_000.0;
    }

    private static string NormalizeEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string norm = value.Trim().ToLowerInvariant();
        return norm is "low" or "medium" or "high" ? norm : "medium";
    }

    private (double InRate, double OutRate, double WriteRate, double ReadRate) GetRatesPerMillion(string? overrideModel = null)
    {
        string effectiveModel = string.IsNullOrWhiteSpace(overrideModel) ? (Model ?? string.Empty) : overrideModel;
        bool isPrimaryModel = effectiveModel.Equals(Model ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var modelLower = effectiveModel.ToLowerInvariant();

        // Standard Anthropic API rates per million tokens, overridable via appsettings.json for primary model.
        (double defIn, double defOut, double defWrite, double defRead) = modelLower switch
        {
            var m when m.Contains("opus") => (5.00, 25.00, 6.25, 0.50),
            var m when m.Contains("sonnet") => (3.00, 15.00, 3.75, 0.30),
            var m when m.Contains("haiku-4") || m.Contains("haiku-3") => (1.00, 5.00, 1.25, 0.10),
            _ => (0.10, 0.50, 0.125, 0.01) // Claude Haiku 5.5 standard tier
        };

        if (!isPrimaryModel)
        {
            return (defIn, defOut, defWrite, defRead);
        }

        return (
            InputCostPerMillionTokens ?? defIn,
            OutputCostPerMillionTokens ?? defOut,
            CacheWriteCostPerMillionTokens ?? defWrite,
            CacheReadCostPerMillionTokens ?? defRead
        );
    }
}
