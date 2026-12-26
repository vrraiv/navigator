namespace SkydiveWin.Services;

public interface IScreenCaptureService
{
    ScreenScaleMap GetCurrentScaleMap();
    void ResetDiffBaseline();
    void CommitDiffBaseline(ScreenCaptureFrame frame);
    ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true);
    ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true);
    ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame);

    Task<DriftCheckResult> EvaluatePreClickDriftAsync(
        ScreenCaptureFrame decisionFrame,
        int targetPhysicalX,
        int targetPhysicalY,
        CancellationToken ct);

    NativeZoomCrop CaptureNativeZoomCrop(
        ScreenScaleMap scaleMap,
        double modelCenterX,
        double modelCenterY,
        int desiredPhysicalWidth = 640,
        int desiredPhysicalHeight = 400,
        byte[]? existingNativeBgra = null);

    Task<UiSettleResult> WaitForUiSettleDetailedAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0020);

    Task<double> WaitForUiSettleAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0020);
}
