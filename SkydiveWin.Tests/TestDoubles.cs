using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin.Tests;

// Test doubles that several test files used to define separately, each an exact copy of the others.

/// <summary>Answers every HTTP request with the text the test supplies.</summary>
internal sealed class StubResponseHandler(Func<string, string> fn) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fn(body), Encoding.UTF8, "application/json") };
    }
}

/// <summary>An overlay that shows nothing.</summary>
internal sealed class SilentOverlay : IOverlayPresenter
{
    public int PersistentAnnotationCount => 0;
    public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }
    public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
    public void UpdateListeningLevel(double level) { }
    public void ClearAnnotations() { }
    public void ClearPersistentAnnotations() { }
    public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
    public void HideActionHud() { }
    public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
    public void ShowAnnotation(AnnotationSpec spec) { }
    public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
    public void ClearSelectedRegionFrame() { }
    public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
    public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
    public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
}

/// <summary>A screen capture that always returns the same small frame.</summary>
internal sealed class FixedFrameCapture : IScreenCaptureService
{
    private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
    public ScreenScaleMap GetCurrentScaleMap() => _map;
    public void ResetDiffBaseline() { }
    public void CommitDiffBaseline(ScreenCaptureFrame frame) { }
    public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true) => CaptureRegion(_map, updateBaseline, true);
    public ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true) =>
        new() { JpegBytes = encodeJpeg ? [0xFF, 0xD8] : [], Base64Jpeg = encodeJpeg ? "/9g=" : "", BgraPixels = new byte[16], NativeBgraPixels = new byte[16], ScaleMap = scaleMap, DiffFromPrevious = 1.0 };
    public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame) =>
        new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", BgraPixels = frame.BgraPixels, NativeBgraPixels = frame.NativeBgraPixels, ScaleMap = frame.ScaleMap, DiffFromPrevious = frame.DiffFromPrevious };
    public Task<DriftCheckResult> EvaluatePreClickDriftAsync(ScreenCaptureFrame decisionFrame, int targetPhysicalX, int targetPhysicalY, CancellationToken ct) =>
        Task.FromResult(new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));
    public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null) =>
        new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", PhysicalLeft = 0, PhysicalTop = 0, PhysicalWidth = desiredPhysicalWidth, PhysicalHeight = desiredPhysicalHeight, ModelLeft = 0, ModelTop = 0, ModelRight = 200, ModelBottom = 150 };
    public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
        Task.FromResult(new UiSettleResult(0.0, true, 150));
    public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
}

/// <summary>Answers every HTTP request with JSON built from the request body.</summary>
internal sealed class StubJsonHandler : HttpMessageHandler
{
    private readonly Func<string, string> _fn;
    public StubJsonHandler(Func<string, string> fn) => _fn = fn;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_fn(body), Encoding.UTF8, "application/json") };
    }
}
