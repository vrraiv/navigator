using SkydiveWin.Models;

namespace SkydiveWin.Services;

public interface IAgentController
{
    bool IsRunning { get; }
    bool CanContinue { get; }
    TokenUsageSnapshot SessionUsage { get; }
    event Action<string>? LogMessage;
    event Action<AgentRunState, TokenUsageSnapshot, bool>? StateChanged;

    Task RunAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        CancellationToken cancellationToken);

    Task ContinueAsync(CancellationToken cancellationToken);
}
