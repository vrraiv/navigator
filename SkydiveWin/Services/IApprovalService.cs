namespace SkydiveWin.Services;

public sealed record ApprovalRequest(
    string Title,
    string RawCommand,
    string Reason,
    IReadOnlyList<string> TargetPaths,
    bool IsReversible,
    int TimeoutSeconds,
    // Heading above the boxed content, for cards that show text, a key or a list rather than a command.
    string? ContentLabel = null,
    // Replaces the default "Reported as (not) reversible" badge with a plain statement.
    string? UndoNote = null);

public sealed record ApprovalDecision(
    bool Approved,
    string Source);

public interface IApprovalService
{
    Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);
}
