using SkydiveWin.Services;

namespace SkydiveWin.Models;

public enum AnnotationStyle
{
    Target,
    Box,
    Highlight,
    Arrow,
    Callout,
    Spotlight,
    MarginNote,
    Underline,
    Bracket,
    Polyline,
    Freehand,
    Step,
    Connector
}

/// <summary>
/// Describes a visual overlay annotation in physical screen coordinates.
/// Supports transient previews as well as persistent (pinned) highlights, arrows, callouts,
/// spotlights, paper-adaptive margin notes, underlines, and editorial brackets.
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
    IntPtr AnchorWindowHandle,
    bool IsLightBackground = false,
    bool IsSystemOwned = false,
    string? ClientId = null,
    int? StepNumber = null,
    IReadOnlyList<PhysicalPoint>? PhysicalPoints = null,
    bool Closed = false,
    bool ArrowEnd = false,
    bool Dashed = false,
    bool Curved = true,
    string? FromMarkClientId = null,
    string? ToMarkClientId = null,
    PhysicalRect? ConnectorFromBounds = null,
    PhysicalRect? ConnectorToBounds = null,
    IReadOnlyList<PhysicalRect>? SpotlightCutouts = null);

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

/// <summary>
/// Cursor snapshot captured at the exact moment Push-to-Talk voice recording begins, enabling
/// cursor-aware "Point & Ask" with an automatic 1:1 480x320 crop centered on what the user pointed at.
/// </summary>
public sealed record CursorPointContext(
    int PhysicalX,
    int PhysicalY,
    IntPtr RootWindowHandle,
    string WindowTitle,
    string ProcessName,
    PointHitTestSummary? HitTest,
    DateTimeOffset CapturedAtUtc = default)
{
    public bool IsExpired(DateTimeOffset nowUtc, TimeSpan maxAge) =>
        CapturedAtUtc != default && (nowUtc - CapturedAtUtc) > maxAge;
}
