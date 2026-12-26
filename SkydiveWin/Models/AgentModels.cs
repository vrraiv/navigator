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
    Stopped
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
    int FastPathCount = 0)
{
    public static readonly TokenUsageSnapshot Zero = new(0, 0, 0, 0, 0.0);

    public double LastTurnTokensPerSecond =>
        LastTurnDurationMs > 0 && LastTurnOutputTokens > 0
            ? LastTurnOutputTokens / (LastTurnDurationMs / 1000.0)
            : 0.0;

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
        long turnDurationMs = 0) =>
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
            FastPathCount);

    public TokenUsageSnapshot AddFastPath() =>
        this with { FastPathCount = FastPathCount + 1 };
}
