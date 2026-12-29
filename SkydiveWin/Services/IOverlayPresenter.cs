using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Abstraction over visual overlay rendering so AgentController is decoupled from concrete WPF windows.
/// </summary>
public interface IOverlayPresenter
{
    private static readonly IReadOnlyDictionary<string, PhysicalRect> EmptyPinnedMarkBounds =
        new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);

    int PersistentAnnotationCount { get; }
    int ModelPinnedAnnotationCount => PersistentAnnotationCount;
    int HighestPinnedStepNumber => 0;
    PhysicalRect? ActiveApprovalPhysicalRect => null;
    IReadOnlyDictionary<string, PhysicalRect> GetPinnedMarkBoundsByClientId() => EmptyPinnedMarkBounds;
    event Action<int>? PersistentAnnotationCountChanged;

    void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false);
    void UpdateListeningLevel(double level);
    void ClearAnnotations();
    void ClearPersistentAnnotations();
    void RemovePersistentAnnotation(string id) { }
    void NotifyForegroundScrollKey(IntPtr foregroundRootHwnd, int virtualKey, bool altDown) { }

    void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation);
    void HideActionHud();
    void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500);

    void ShowAnnotation(AnnotationSpec spec);

    void ShowAnnotations(IReadOnlyList<AnnotationSpec> specs, bool clearExisting = false)
    {
        if (clearExisting)
        {
            ClearPersistentAnnotations();
        }

        foreach (AnnotationSpec spec in specs)
        {
            ShowAnnotation(spec);
        }
    }
    void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight);
    void ClearSelectedRegionFrame();

    void ShowCursorTrail(
        int startPhysicalX,
        int startPhysicalY,
        int endPhysicalX,
        int endPhysicalY,
        int durationMs = 350);

    void ShowTargetHighlight(
        int physicalX,
        int physicalY,
        string? label,
        OverlayAccent accent,
        int durationMs = 900);

    void ShowBoundingBox(
        int physicalX,
        int physicalY,
        int physicalWidth,
        int physicalHeight,
        string? label,
        OverlayAccent accent,
        int durationMs = 1500);
}
