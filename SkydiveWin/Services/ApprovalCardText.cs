namespace SkydiveWin.Services;

/// <summary>
/// The lines an approval card composes from its request, kept apart from the window so they can be tested.
/// </summary>
public static class ApprovalCardText
{
    /// <summary>The heading over the boxed content: "TEXT TO TYPE", or "SCRIPT · 4 lines" when there are several.</summary>
    public static string ContentHeader(ApprovalRequest request)
    {
        int lineCount = string.IsNullOrEmpty(request.RawCommand)
            ? 0
            : request.RawCommand.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').Length;
        string label = string.IsNullOrWhiteSpace(request.ContentLabel) ? "ACTION TO RUN" : request.ContentLabel;
        return lineCount <= 1 && request.ContentLabel is not null
            ? label
            : $"{label} · {lineCount} {(lineCount == 1 ? "line" : "lines")}";
    }

    /// <summary>
    /// The line naming what is affected, or null when there is nothing to name. Script cards say "Expected to
    /// affect", because the paths are the assistant's own estimate. Other cards say "Where".
    /// </summary>
    public static string? TargetLine(ApprovalRequest request)
    {
        if (request.TargetPaths is not { Count: > 0 })
        {
            return null;
        }

        string label = string.IsNullOrWhiteSpace(request.TargetLabel) ? "Expected to affect" : request.TargetLabel;
        return $"{label}: {string.Join(", ", request.TargetPaths.Take(6))}"
            + (request.TargetPaths.Count > 6 ? $" (+{request.TargetPaths.Count - 6} more)" : string.Empty);
    }

    /// <summary>
    /// The note about undoing the action. When the card supplies none, the note says who is making the claim.
    /// </summary>
    public static string UndoNote(ApprovalRequest request) =>
        !string.IsNullOrWhiteSpace(request.UndoNote)
            ? request.UndoNote
            : request.IsReversible ? "Navigator says this can be undone" : "Navigator says this can't be undone";
}
