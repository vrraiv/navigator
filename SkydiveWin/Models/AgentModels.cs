namespace SkydiveWin.Models;

public enum AgentRunState
{
    Idle,
    Listening,
    Transcribing,
    Thinking,
    Clicking,
    Typing,
    Scrolling,
    Annotating,
    RunningCommand,
    Waiting,
    Stopped,

    /// <summary>An approval card is on screen and nothing happens until the user answers it.</summary>
    NeedsApproval,

    /// <summary>Navigator paused so the user can complete a step (such as signing in, 2FA, or a password/card field).</summary>
    NeedsUserAction
}

public sealed record UserActionHandoff(
    string Message,
    string OriginalInstruction = "",
    string? TargetAppName = null,
    string? TargetWindowTitle = null,
    string? HighlightLabel = null,
    string? HighlightAnnotationId = null)
{
    public const string ContinuePrefix = "I have finished the manual step. Continue with my original request: ";

    public static string BuildContinueInstruction(string? originalInstruction)
    {
        string trimmed = (originalInstruction ?? string.Empty).Trim();
        if (trimmed.StartsWith(ContinuePrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[ContinuePrefix.Length..].Trim();
        }

        return trimmed.Length > 0
            ? ContinuePrefix + trimmed
            : "I have finished the manual step. Please continue with my previous request.";
    }

    public static string FormatBannerHeading(string? targetAppName, string? targetWindowTitle)
    {
        string app = (targetAppName ?? string.Empty).Trim();
        string title = (targetWindowTitle ?? string.Empty).Trim();
        if (title.Length > 64)
        {
            title = title[..63] + "…";
        }

        if (app.Length > 0 && title.Length > 0)
        {
            return $"PAUSED IN {app.ToUpperInvariant()} · {title}";
        }

        if (app.Length > 0)
        {
            return $"PAUSED IN {app.ToUpperInvariant()}";
        }

        return "PAUSED — MANUAL STEP";
    }
}

public enum OverlayAccent
{
    Click,
    DoubleClick,
    RightClick,
    TypeOrKey,
    Scroll,
    Annotation,
    DryRun
}

public sealed record TokenUsageSnapshot(
    long InputTokens,
    long OutputTokens,
    long CacheCreationInputTokens,
    long CacheReadInputTokens,
    double EstimatedCostUsd,
    int TurnCount = 0,
    long LastTurnOutputTokens = 0,
    long LastTurnDurationMs = 0,
    long TotalTurnDurationMs = 0,
    double LastTurnCostUsd = 0.0,
    int FastPathCount = 0,
    long LastTurnTtftMs = 0,
    long LastTurnGenerationMs = 0,
    bool HasUnknownPrice = false,
    double KnownCostUsd = 0.0)
{
    public static readonly TokenUsageSnapshot Zero = new(0, 0, 0, 0, 0.0);

    public double LastTurnTokensPerSecond
    {
        get
        {
            long speedMs = LastTurnGenerationMs > 0 ? LastTurnGenerationMs : LastTurnDurationMs;
            return speedMs > 0 && LastTurnOutputTokens > 0
                ? LastTurnOutputTokens / (speedMs / 1000.0)
                : 0.0;
        }
    }

    public double AverageTokensPerSecond =>
        TotalTurnDurationMs > 0 && OutputTokens > 0
            ? OutputTokens / (TotalTurnDurationMs / 1000.0)
            : 0.0;

    public double CacheHitRatio
    {
        get
        {
            long totalIn = InputTokens + CacheCreationInputTokens + CacheReadInputTokens;
            return totalIn > 0 ? (double)CacheReadInputTokens / totalIn : 0.0;
        }
    }

    public TokenUsageSnapshot Add(
        long addInput,
        long addOutput,
        long addCacheWrite,
        long addCacheRead,
        double addCostUsd,
        long turnDurationMs = 0,
        long ttftMs = 0,
        long generationMs = 0,
        bool isPriceKnown = true,
        double? knownCostUsd = null) =>
        new(
            InputTokens + Math.Max(0, addInput),
            OutputTokens + Math.Max(0, addOutput),
            CacheCreationInputTokens + Math.Max(0, addCacheWrite),
            CacheReadInputTokens + Math.Max(0, addCacheRead),
            EstimatedCostUsd + addCostUsd,
            TurnCount + 1,
            Math.Max(0, addOutput),
            turnDurationMs,
            TotalTurnDurationMs + Math.Max(0, turnDurationMs),
            addCostUsd,
            FastPathCount,
            ttftMs,
            generationMs,
            HasUnknownPrice || !isPriceKnown,
            KnownCostUsd + (isPriceKnown ? (knownCostUsd ?? addCostUsd) : 0.0));

    public TokenUsageSnapshot AddExternal(
        long addInput,
        long addOutput,
        double addCostUsd,
        long addCacheWrite = 0,
        long addCacheRead = 0,
        bool isPriceKnown = true,
        double? knownCostUsd = null) =>
        this with
        {
            InputTokens = InputTokens + Math.Max(0, addInput),
            OutputTokens = OutputTokens + Math.Max(0, addOutput),
            CacheCreationInputTokens = CacheCreationInputTokens + Math.Max(0, addCacheWrite),
            CacheReadInputTokens = CacheReadInputTokens + Math.Max(0, addCacheRead),
            EstimatedCostUsd = EstimatedCostUsd + addCostUsd,
            HasUnknownPrice = HasUnknownPrice || !isPriceKnown,
            KnownCostUsd = KnownCostUsd + (isPriceKnown ? (knownCostUsd ?? addCostUsd) : 0.0)
        };

    public TokenUsageSnapshot AddFastPath() =>
        this with { FastPathCount = FastPathCount + 1 };
}
