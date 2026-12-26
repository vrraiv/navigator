using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Abstraction over visual overlay rendering so AgentController is decoupled from concrete WPF windows.
/// </summary>
public interface IOverlayPresenter
{
    void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false);
    void UpdateListeningLevel(double level);
    void ClearAnnotations();

    void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation);
    void HideActionHud();
    void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500);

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
