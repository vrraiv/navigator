namespace SkydiveWin.Services;

public interface IScreenCaptureService
{
    ScreenScaleMap GetCurrentScaleMap();
    void ResetDiffBaseline();
    void CommitDiffBaseline(ScreenCaptureFrame frame);
    ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true);
    ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true);
    ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame);

    Task<double> WaitForUiSettleAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0025);
}
