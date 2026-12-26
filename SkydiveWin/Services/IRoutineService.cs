namespace SkydiveWin.Services;

/// <summary>
/// Plain-English reusable voice/tray routine. Stores ONLY human-readable goals and steps —
/// never raw tool JSON, PowerShell scripts, or screenshots. Replays always pass through
/// Navigator's normal approval and send-guard gates.
/// </summary>
public sealed record SavedRoutine(
    string Id,
    string Name,
    string TriggerPhrase,
    string Goal,
    IReadOnlyList<string> Steps,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastRunAtUtc = null);

public sealed record RoutineDraft(
    string Name,
    string TriggerPhrase,
    string Goal,
    IReadOnlyList<string> Steps);

public interface IRoutineService
{
    IReadOnlyList<SavedRoutine> ListRoutines();
    event Action? RoutinesChanged;

    SavedRoutine SaveRoutine(RoutineDraft draft);
    bool DeleteRoutine(string idOrName);
    SavedRoutine? TryMatchVoiceTrigger(string? transcript);
    void MarkRoutineRun(string id);
    string BuildExecutionInstruction(SavedRoutine routine);
}
