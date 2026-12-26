namespace SkydiveWin.Services;

public sealed record ArtifactRenderRequest(
    string Id,
    string Title,
    string Html,
    int? PhysicalX,
    int? PhysicalY,
    int? PhysicalWidth,
    int? PhysicalHeight,
    IntPtr AnchorWindowHandle,
    bool ForceReanchor = false);

public sealed record ArtifactRenderResult(
    bool Success,
    string Id,
    string Title,
    int PhysicalLeft,
    int PhysicalTop,
    int PhysicalWidth,
    int PhysicalHeight,
    IReadOnlyList<string> RuntimeErrors,
    string? ErrorMessage = null);

/// <summary>
/// Abstraction over onscreen interactive artifact windows so AgentController remains
/// decoupled from WebView2 and fully unit-testable headless.
/// </summary>
public interface IArtifactPresenter
{
    bool IsRuntimeAvailable { get; }
    int ActiveArtifactCount { get; }
    event Action<int>? ActiveArtifactCountChanged;

    bool IsArtifactWindowHandle(IntPtr hwnd);
    Task<ArtifactRenderResult> RenderArtifactAsync(ArtifactRenderRequest request, CancellationToken ct);
    int CloseArtifacts(string? id = null);
    Task<IAsyncDisposable?> TemporarilyHideForPointAsync(int physicalX, int physicalY);
}
