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
    double EstimatedCostUsd)
{
    public static readonly TokenUsageSnapshot Zero = new(0, 0, 0, 0, 0.0);

    public TokenUsageSnapshot Add(
        long addInput,
        long addOutput,
        long addCacheWrite,
        long addCacheRead,
        double addCostUsd) =>
        new(
            InputTokens + addInput,
            OutputTokens + addOutput,
            CacheCreationInputTokens + addCacheWrite,
            CacheReadInputTokens + addCacheRead,
            EstimatedCostUsd + addCostUsd);
}
