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
    NeedsApproval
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
    long LastTurnGenerationMs = 0)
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
        long generationMs = 0) =>
        new(
            InputTokens + addInput,
            OutputTokens + addOutput,
            CacheCreationInputTokens + addCacheWrite,
            CacheReadInputTokens + addCacheRead,
            EstimatedCostUsd + addCostUsd,
            TurnCount + 1,
            addOutput,
            turnDurationMs,
            TotalTurnDurationMs + Math.Max(0, turnDurationMs),
            addCostUsd,
            FastPathCount,
            ttftMs,
            generationMs);

    public TokenUsageSnapshot AddExternal(
        long addInput,
        long addOutput,
        double addCostUsd) =>
        this with
        {
            InputTokens = InputTokens + addInput,
            OutputTokens = OutputTokens + addOutput,
            EstimatedCostUsd = EstimatedCostUsd + addCostUsd
        };

    public TokenUsageSnapshot AddFastPath() =>
        this with { FastPathCount = FastPathCount + 1 };
}
