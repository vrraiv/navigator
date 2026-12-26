using SkydiveWin.Services;

namespace SkydiveWin.Models;

public enum AnnotationStyle
{
    Target,
    Box,
    Highlight,
    Arrow,
    Callout,
    Spotlight
}

/// <summary>
/// Describes a visual overlay annotation in physical screen coordinates.
/// Supports transient previews as well as persistent (pinned) highlights, arrows, callouts, and spotlights.
/// </summary>
public sealed record AnnotationSpec(
    string Id,
    AnnotationStyle Style,
    int PhysicalX,
    int PhysicalY,
    int PhysicalWidth,
    int PhysicalHeight,
    int? FromPhysicalX,
    int? FromPhysicalY,
    string? Label,
    string? Body,
    OverlayAccent Accent,
    bool Persist,
    int DurationMs,
    IntPtr AnchorWindowHandle);

/// <summary>
/// Represents a user-selected screen region captured fresh on turn 1 for focused visual queries.
/// </summary>
public sealed record SelectedScreenRegion(
    int PhysicalLeft,
    int PhysicalTop,
    int PhysicalWidth,
    int PhysicalHeight,
    ScreenCaptureFrame? CropFrame,
    IntPtr AnchorWindowHandle,
    string WindowTitle);
