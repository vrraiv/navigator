using SkydiveWin.Models;

namespace SkydiveWin.Services;

public interface IAgentController
{
    bool IsRunning { get; }
    bool CanContinue { get; }
    bool HasActiveThread { get; }
    int ThreadTurnCount { get; }
    TokenUsageSnapshot SessionUsage { get; }
    event Action<string>? LogMessage;
    event Action<string>? ActivityMessage;
    event Action<AgentRunState, TokenUsageSnapshot, bool>? StateChanged;
    event Action<TokenUsageSnapshot>? UsageChanged;
    event Action<UserActionHandoff>? UserActionNeeded;

    Task RunAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        CancellationToken cancellationToken,
        SelectedScreenRegion? selectedRegion = null,
        CursorPointContext? cursorContext = null,
        bool startNewThread = false);

    Task ContinueAsync(CancellationToken cancellationToken);
    void ResetThread(string? reason = null);
    void ClearPendingUserAction();
    void RecordExternalUsage(
        long inputTokens,
        long outputTokens,
        double costUsd,
        long cacheWriteTokens = 0,
        long cacheReadTokens = 0,
        bool isPriceKnown = true,
        double? knownCostUsd = null,
        bool recordInSpendTracker = true);
}
