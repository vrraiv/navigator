using System.Windows;

namespace SkydiveWin.Services;

public interface IUiAutomationService
{
    Task<ForegroundUiContext> ExtractForegroundContextAsync(
        ScreenScaleMap scaleMap,
        IntPtr preferredFallbackWindow,
        CancellationToken cancellationToken);

    Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(
        int snapshotId,
        int elementId,
        ScreenScaleMap scaleMap,
        CancellationToken ct);

    Task<FocusVerificationResult> VerifyFocusAfterClickAsync(
        int snapshotId,
        int elementId,
        Rect clickedLivePhysicalBounds,
        int maxPollMs,
        CancellationToken ct);

    Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct);

    Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct);

    Task<PointHitTestSummary> HitTestPhysicalPointAsync(
        int physicalX,
        int physicalY,
        CancellationToken ct);

    IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow);
}
