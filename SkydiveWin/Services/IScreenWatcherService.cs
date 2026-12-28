namespace SkydiveWin.Services;

public enum ScreenWatchMode
{
    Change,
    Settle
}

public sealed record ScreenWatcherRequest(
    string Title,
    ScreenWatchMode Mode,
    IntPtr TargetWindowHandle,
    int? RegionPhysicalLeft = null,
    int? RegionPhysicalTop = null,
    int? RegionPhysicalWidth = null,
    int? RegionPhysicalHeight = null,
    string? Condition = null,
    bool VerifyWithAi = true,
    int MaxDurationMinutes = 60,
    double ChangeThreshold = 0.015,
    double SettleThreshold = 0.0020,
    int RequiredStableFrames = 3);

public sealed record ScreenWatcherSummary(
    string Id,
    string Title,
    ScreenWatchMode Mode,
    string WindowTitle,
    string? Condition,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ScreenWatcherTriggerEvent(
    string WatcherId,
    string Title,
    string Summary,
    bool Expired,
    bool WindowClosed,
    double CostUsd = 0.0,
    bool IsPriceKnown = true);

public sealed record WatcherAiCheckResult(
    bool Triggered,
    string Summary,
    long InputTokens,
    long OutputTokens,
    long CacheCreationInputTokens = 0,
    long CacheReadInputTokens = 0,
    string? ResponseModel = null);

public sealed record WatcherUsageEvent(
    long InputTokens,
    long OutputTokens,
    long CacheWriteTokens,
    long CacheReadTokens,
    CostEstimate Estimate);

/// <summary>
/// Abstraction over zero-token ambient screen watchers (PrintWindow polling + optional rate-limited
/// tool-less verification) so AgentController remains decoupled and unit-testable headless.
/// </summary>
public interface IScreenWatcherService
{
    int ActiveWatcherCount { get; }
    event Action<int>? ActiveWatcherCountChanged;
    event Action<ScreenWatcherTriggerEvent>? WatcherTriggered;
    event Action<string, string>? WatcherSpendLimitPaused { add { } remove { } }
    event Action<WatcherUsageEvent>? WatcherUsageRecorded;
    event Action<long, long, double>? WatcherUsageIncurred;

    ScreenWatcherSummary StartWatcher(ScreenWatcherRequest request);
    int StopWatchers(string? id = null);
    IReadOnlyList<ScreenWatcherSummary> ListWatchers();
}
