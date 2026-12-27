using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public readonly record struct ScreenScaleMap(
    int OriginX,
    int OriginY,
    int PhysicalWidth,
    int PhysicalHeight,
    int TargetWidth,
    int TargetHeight)
{
    public double ScaleX => (double)PhysicalWidth / TargetWidth;
    public double ScaleY => (double)PhysicalHeight / TargetHeight;

    public (int PhysicalX, int PhysicalY) ModelToPhysical(double modelX, double modelY)
    {
        double clampedX = Math.Clamp(modelX, 0, TargetWidth);
        double clampedY = Math.Clamp(modelY, 0, TargetHeight);

        int px = OriginX + (int)Math.Round(clampedX * ScaleX);
        int py = OriginY + (int)Math.Round(clampedY * ScaleY);

        px = Math.Clamp(px, OriginX, OriginX + Math.Max(1, PhysicalWidth) - 1);
        py = Math.Clamp(py, OriginY, OriginY + Math.Max(1, PhysicalHeight) - 1);
        return (px, py);
    }

    public (double ModelX, double ModelY) PhysicalToModelPoint(double physicalX, double physicalY)
    {
        double mx = (physicalX - OriginX) / ScaleX;
        double my = (physicalY - OriginY) / ScaleY;
        return (Math.Clamp(mx, 0, TargetWidth), Math.Clamp(my, 0, TargetHeight));
    }

    public (int PhysicalWidth, int PhysicalHeight) ModelSizeToPhysical(double modelWidth, double modelHeight)
    {
        int pw = Math.Max(1, (int)Math.Round(Math.Max(1, modelWidth) * ScaleX));
        int ph = Math.Max(1, (int)Math.Round(Math.Max(1, modelHeight) * ScaleY));
        return (pw, ph);
    }

    public (int X, int Y, int Width, int Height) PhysicalRectToModel(
        double physLeft,
        double physTop,
        double physWidth,
        double physHeight)
    {
        int mx = (int)Math.Round((physLeft - OriginX) / ScaleX);
        int my = (int)Math.Round((physTop - OriginY) / ScaleY);
        int mw = Math.Max(1, (int)Math.Round(physWidth / ScaleX));
        int mh = Math.Max(1, (int)Math.Round(physHeight / ScaleY));
        return (mx, my, mw, mh);
    }

    /// <summary>
    /// Computes aspect-preserving target dimensions capped at maxLongEdge (rounded to even integers).
    /// Avoids distorting non-16:9 panels (e.g. 16:10 or 3:2 laptops) and keeps 4K text legible up to 1568px.
    /// </summary>
    public static (int TargetWidth, int TargetHeight) ComputeTargetDimensions(
        int physicalWidth,
        int physicalHeight,
        int maxLongEdge = 1568)
    {
        int pw = Math.Max(2, physicalWidth);
        int ph = Math.Max(2, physicalHeight);
        int cap = Math.Clamp(maxLongEdge, 320, 1568);

        int longEdge = Math.Max(pw, ph);
        if (longEdge <= cap)
        {
            return (RoundToEven(pw), RoundToEven(ph));
        }

        double scale = (double)cap / longEdge;
        int tw = Math.Max(2, RoundToEven((int)Math.Round(pw * scale)));
        int th = Math.Max(2, RoundToEven((int)Math.Round(ph * scale)));
        return (tw, th);
    }

    private static int RoundToEven(int value) => Math.Max(2, (value / 2) * 2);
}

public readonly record struct UiSettleResult(
    double ResidualDiff,
    bool Settled,
    int ElapsedMs);

public readonly record struct DriftCheckResult(
    bool IsStable,
    double DriftFromDecision,
    double OngoingMotion,
    int PatchWidth,
    int PatchHeight,
    string Reason);

public readonly record struct RegionBackgroundSample(
    byte R,
    byte G,
    byte B,
    double RelativeLuminance,
    bool IsLight);

public sealed class NativeZoomCrop
{
    public required byte[] JpegBytes { get; init; }
    public required string Base64Jpeg { get; init; }
    public required int PhysicalLeft { get; init; }
    public required int PhysicalTop { get; init; }
    public required int PhysicalWidth { get; init; }
    public required int PhysicalHeight { get; init; }
    public required int ModelLeft { get; init; }
    public required int ModelTop { get; init; }
    public required int ModelRight { get; init; }
    public required int ModelBottom { get; init; }
}

public sealed class DisplaySurfaceUnavailableException : InvalidOperationException
{
    public DisplaySurfaceUnavailableException(string message)
        : base(message)
    {
    }
}

public sealed class ScreenCaptureFrame
{
    public required byte[] JpegBytes { get; init; }
    public required string Base64Jpeg { get; init; }
    public required byte[] BgraPixels { get; init; }
    public required byte[] NativeBgraPixels { get; init; }
    public required ScreenScaleMap ScaleMap { get; init; }
    public required double DiffFromPrevious { get; init; }
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Captures the primary display (or an arbitrary ScreenScaleMap region) at native physical resolution
/// plus aspect-ratio-adaptive model resolution (capped below both 1456px long edge and 1.12 MP area so
/// Anthropic never silently rescales server-side), provides caret-filtered texture-aware pre-click drift
/// checks, 3-sample UI settle detection, and 1:1 native physical-pixel zoom crops with outer coordinate rulers.
/// </summary>
public sealed class ScreenCaptureService : IScreenCaptureService
{
    public const int DefaultMaxLongEdge = 1568;
    // Strictly below Anthropic's 1568px long-edge AND ~1.15 MP single-image rescaling thresholds.
    public const int MaxModelLongEdge = 1456;
    public const int MaxModelPixelArea = 1_120_000;

    // 30px outer ruler margin cleanly fits 4-digit model coordinates (e.g. 1000..1456 on portrait/high-res displays).
    private const int ZoomMarginPx = 30;

    private readonly int _jpegQuality;
    private readonly int _maxLongEdge;
    private readonly object _frameLock = new();
    private byte[]? _previousScaledBgra;
    private int _previousScaledW;
    private int _previousScaledH;

    public ScreenCaptureService(int jpegQuality = 78, int maxLongEdge = DefaultMaxLongEdge)
    {
        _jpegQuality = Math.Clamp(jpegQuality, 30, 95);
        _maxLongEdge = Math.Clamp(maxLongEdge, 960, 1568);
    }

    public int MaxLongEdge => _maxLongEdge;

    public static (int TargetWidth, int TargetHeight) ComputeOptimalModelDimensions(int physicalWidth, int physicalHeight)
    {
        int pw = Math.Max(64, physicalWidth);
        int ph = Math.Max(64, physicalHeight);

        if (pw <= MaxModelLongEdge && ph <= MaxModelLongEdge && (long)pw * ph <= MaxModelPixelArea)
        {
            return (pw, ph);
        }

        double edgeScale = (double)MaxModelLongEdge / Math.Max(pw, ph);
        double areaScale = Math.Sqrt((double)MaxModelPixelArea / ((double)pw * ph));
        double scale = Math.Min(edgeScale, areaScale);

        // Align down to multiples of 8 so aspect ratio stays clean and under both budgets.
        int tw = Math.Max(64, ((int)Math.Floor(pw * scale) / 8) * 8);
        int th = Math.Max(64, ((int)Math.Floor(ph * scale) / 8) * 8);
        return (tw, th);
    }

    public ScreenScaleMap GetCurrentScaleMap()
    {
        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int physW = Math.Max(2, bounds.Width);
        int physH = Math.Max(2, bounds.Height);
        var (targetW, targetH) = ComputeOptimalModelDimensions(physW, physH);
        return new ScreenScaleMap(bounds.Left, bounds.Top, physW, physH, targetW, targetH);
    }

    public void ResetDiffBaseline()
    {
        lock (_frameLock)
        {
            _previousScaledBgra = null;
            _previousScaledW = 0;
            _previousScaledH = 0;
        }
    }

    public void CommitDiffBaseline(ScreenCaptureFrame frame)
    {
        if (frame.BgraPixels is not { Length: > 0 })
        {
            return;
        }

        lock (_frameLock)
        {
            _previousScaledBgra = frame.BgraPixels;
            _previousScaledW = frame.ScaleMap.TargetWidth;
            _previousScaledH = frame.ScaleMap.TargetHeight;
        }
    }

    public static byte[] EncodeJpegFromBgra(byte[] bgraPixels, int width, int height, int quality = 78) =>
        EncodeJpeg(bgraPixels, width, height, Math.Clamp(quality, 30, 95));

    /// <summary>
    /// Samples the median background RGB and relative luminance inside a physical pixel rectangle
    /// (relative to the captured frame's top-left) so overlays automatically adapt to light paper vs dark apps.
    /// Using per-channel medians prevents thin text strokes from darkening a white page sample.
    /// </summary>
    public static RegionBackgroundSample SampleRegionBackground(
        byte[]? bgraPixels,
        int imageWidth,
        int imageHeight,
        int rectLeft,
        int rectTop,
        int rectWidth,
        int rectHeight)
    {
        if (bgraPixels is null
            || imageWidth <= 0
            || imageHeight <= 0
            || bgraPixels.Length < imageWidth * imageHeight * 4)
        {
            return new RegionBackgroundSample(0x0B, 0x12, 0x20, 0.06, IsLight: false);
        }

        int x0 = Math.Clamp(rectLeft, 0, imageWidth - 1);
        int y0 = Math.Clamp(rectTop, 0, imageHeight - 1);
        int x1 = Math.Clamp(rectLeft + Math.Max(1, rectWidth), x0 + 1, imageWidth);
        int y1 = Math.Clamp(rectTop + Math.Max(1, rectHeight), y0 + 1, imageHeight);

        int spanW = x1 - x0;
        int spanH = y1 - y0;
        int stepX = Math.Max(1, spanW / 16);
        int stepY = Math.Max(1, spanH / 16);

        var rSamples = new List<byte>(289);
        var gSamples = new List<byte>(289);
        var bSamples = new List<byte>(289);

        int stride = imageWidth * 4;
        for (int y = y0; y < y1; y += stepY)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x += stepX)
            {
                int idx = row + x * 4;
                bSamples.Add(bgraPixels[idx]);
                gSamples.Add(bgraPixels[idx + 1]);
                rSamples.Add(bgraPixels[idx + 2]);
            }
        }

        if (rSamples.Count == 0)
        {
            return new RegionBackgroundSample(0x0B, 0x12, 0x20, 0.06, IsLight: false);
        }

        rSamples.Sort();
        gSamples.Sort();
        bSamples.Sort();

        int mid = rSamples.Count / 2;
        byte r = rSamples[mid];
        byte g = gSamples[mid];
        byte b = bSamples[mid];
        double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        return new RegionBackgroundSample(r, g, b, lum, IsLight: lum >= 0.56);
    }

    public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                return CapturePrimaryMonitorCore(updateBaseline);
            }
            catch (DisplaySurfaceUnavailableException ex)
            {
                lastError = ex;
                if (attempt < 3)
                {
                    Thread.Sleep(250);
                }
            }
        }

        throw lastError!;
    }

    private ScreenCaptureFrame CapturePrimaryMonitorCore(bool updateBaseline)
    {
        var scaleMap = GetCurrentScaleMap();
        return CaptureRegion(scaleMap, updateBaseline, encodeJpeg: true);
    }

    /// <summary>
    /// Captures any physical screen region described by scaleMap at both 1:1 native and scaled model resolution.
    /// When encodeJpeg is false, computes the caret-filtered pixel diff without spending CPU on JPEG encoding.
    /// </summary>
    public ScreenCaptureFrame CaptureRegion(
        ScreenScaleMap scaleMap,
        bool updateBaseline = false,
        bool encodeJpeg = true)
    {
        var (nativeBgra, scaledBgra) = CaptureNativeAndScaledBgra(scaleMap);

        double diff;
        lock (_frameLock)
        {
            diff = _previousScaledBgra is not null
                && _previousScaledW == scaleMap.TargetWidth
                && _previousScaledH == scaleMap.TargetHeight
                && _previousScaledBgra.Length == scaledBgra.Length
                ? ComputeCaretFilteredFrameDiffRatio(_previousScaledBgra, scaledBgra, scaleMap.TargetWidth, scaleMap.TargetHeight)
                : 1.0;

            if (updateBaseline)
            {
                _previousScaledBgra = scaledBgra;
                _previousScaledW = scaleMap.TargetWidth;
                _previousScaledH = scaleMap.TargetHeight;
            }
        }

        byte[] jpeg = encodeJpeg
            ? EncodeJpeg(scaledBgra, scaleMap.TargetWidth, scaleMap.TargetHeight, _jpegQuality)
            : Array.Empty<byte>();

        return new ScreenCaptureFrame
        {
            JpegBytes = jpeg,
            Base64Jpeg = jpeg.Length > 0 ? Convert.ToBase64String(jpeg) : string.Empty,
            BgraPixels = scaledBgra,
            NativeBgraPixels = nativeBgra,
            ScaleMap = scaleMap,
            DiffFromPrevious = diff
        };
    }

    public byte[] CaptureNativeMonitorBgra(ScreenScaleMap scaleMap) =>
        CaptureRectBgra(
            scaleMap.OriginX,
            scaleMap.OriginY,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight);

    /// <summary>
    /// Encodes a previously captured BGRA frame to JPEG on demand (e.g. when a diff check decides to send it).
    /// </summary>
    public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame)
    {
        if (frame.JpegBytes.Length > 0)
        {
            return frame;
        }

        byte[] jpeg = EncodeJpeg(frame.BgraPixels, frame.ScaleMap.TargetWidth, frame.ScaleMap.TargetHeight, _jpegQuality);
        return new ScreenCaptureFrame
        {
            JpegBytes = jpeg,
            Base64Jpeg = Convert.ToBase64String(jpeg),
            BgraPixels = frame.BgraPixels,
            NativeBgraPixels = frame.NativeBgraPixels,
            ScaleMap = frame.ScaleMap,
            DiffFromPrevious = frame.DiffFromPrevious,
            CapturedAt = frame.CapturedAt
        };
    }

    /// <summary>
    /// Texture-aware, structure-normalized, caret-filtered pre-click local drift guard executed on a worker thread
    /// right before SendInput (and before moving the mouse cursor). Captures ONLY the target patch rectangle via GDI.
    /// </summary>
    public async Task<DriftCheckResult> EvaluatePreClickDriftAsync(
        ScreenCaptureFrame decisionFrame,
        int targetPhysicalX,
        int targetPhysicalY,
        CancellationToken ct)
    {
        var scaleMap = decisionFrame.ScaleMap;
        int localX = Math.Clamp(targetPhysicalX - scaleMap.OriginX, 0, scaleMap.PhysicalWidth - 1);
        int localY = Math.Clamp(targetPhysicalY - scaleMap.OriginY, 0, scaleMap.PhysicalHeight - 1);

        var (patchLeft, patchTop, patchW, patchH, edgePixels) = SelectStructuralPatchRect(
            decisionFrame.NativeBgraPixels,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight,
            localX,
            localY);

        byte[] decisionPatch = ExtractSubRectBgra(
            decisionFrame.NativeBgraPixels,
            scaleMap.PhysicalWidth,
            patchLeft,
            patchTop,
            patchW,
            patchH);

        int absLeft = scaleMap.OriginX + patchLeft;
        int absTop = scaleMap.OriginY + patchTop;

        byte[] fresh1Patch = await Task.Run(
            () => CaptureRectBgra(absLeft, absTop, patchW, patchH, patchW, patchH),
            ct);

        var (areaDrift, structureDrift, changedPixels) = ComputeStructuralPatchDrift(
            decisionPatch,
            fresh1Patch,
            patchW,
            patchH,
            edgePixels);

        // Abort if either absolute/structural shift (catches 1px white-on-white border shifts even in 440x300 patches!)
        // or area-wide drift (catches filled popups/dropdowns appearing over blank space) exceeds threshold.
        bool drifted = areaDrift > 0.018 || (changedPixels >= 260 && structureDrift > 0.24);
        if (drifted)
        {
            return new DriftCheckResult(
                IsStable: false,
                DriftFromDecision: Math.Max(areaDrift, Math.Min(1.0, structureDrift)),
                OngoingMotion: 0,
                PatchWidth: patchW,
                PatchHeight: patchH,
                Reason: $"Target region ({patchW}×{patchH}px) shifted since screenshot ({changedPixels} px changed, structural drift {structureDrift:P0}, area {areaDrift:P1}).");
        }

        await Task.Delay(85, ct);
        byte[] fresh2Patch = await Task.Run(
            () => CaptureRectBgra(absLeft, absTop, patchW, patchH, patchW, patchH),
            ct);

        var (areaMotion, structureMotion, motionPixels) = ComputeStructuralPatchDrift(
            fresh1Patch,
            fresh2Patch,
            patchW,
            patchH,
            edgePixels);

        bool moving = areaMotion > 0.009 || (motionPixels >= 220 && structureMotion > 0.20);
        if (moving)
        {
            return new DriftCheckResult(
                IsStable: false,
                DriftFromDecision: areaDrift,
                OngoingMotion: Math.Max(areaMotion, Math.Min(1.0, structureMotion)),
                PatchWidth: patchW,
                PatchHeight: patchH,
                Reason: $"Target region ({patchW}×{patchH}px) is actively animating ({motionPixels} px moving between frames).");
        }

        return new DriftCheckResult(
            IsStable: true,
            DriftFromDecision: areaDrift,
            OngoingMotion: areaMotion,
            PatchWidth: patchW,
            PatchHeight: patchH,
            Reason: "Stable");
    }

    /// <summary>
    /// Creates a 1:1 native physical-pixel crop centered at model (modelCenterX, modelCenterY),
    /// surrounded by a 24px dark margin ruler stamped with full-screen model coordinate ticks
    /// so target pixels are never occluded by crosshairs and coordinates need no space conversion.
    /// </summary>
    public NativeZoomCrop CaptureNativeZoomCrop(
        ScreenScaleMap scaleMap,
        double modelCenterX,
        double modelCenterY,
        int desiredPhysicalWidth = 640,
        int desiredPhysicalHeight = 400,
        byte[]? existingNativeBgra = null)
    {
        byte[] native = existingNativeBgra is not null
            && existingNativeBgra.Length == scaleMap.PhysicalWidth * scaleMap.PhysicalHeight * 4
            ? existingNativeBgra
            : CaptureNativeMonitorBgra(scaleMap);

        var (centerPx, centerPy) = scaleMap.ModelToPhysical(modelCenterX, modelCenterY);
        int localCx = centerPx - scaleMap.OriginX;
        int localCy = centerPy - scaleMap.OriginY;

        int cropW = Math.Clamp(desiredPhysicalWidth, 160, Math.Min(1100, scaleMap.PhysicalWidth));
        int cropH = Math.Clamp(desiredPhysicalHeight, 120, Math.Min(760, scaleMap.PhysicalHeight));

        int cropLeft = Math.Clamp(localCx - cropW / 2, 0, Math.Max(0, scaleMap.PhysicalWidth - cropW));
        int cropTop = Math.Clamp(localCy - cropH / 2, 0, Math.Max(0, scaleMap.PhysicalHeight - cropH));

        int outW = cropW + ZoomMarginPx * 2;
        int outH = cropH + ZoomMarginPx * 2;
        byte[] outBgra = new byte[outW * outH * 4];

        // Fill dark slate ruler frame (#0F172A -> B=0x2A, G=0x17, R=0x0F)
        for (int i = 0; i < outBgra.Length; i += 4)
        {
            outBgra[i] = 0x2A;
            outBgra[i + 1] = 0x17;
            outBgra[i + 2] = 0x0F;
            outBgra[i + 3] = 0xFF;
        }

        // Copy 1:1 native pixels into interior [ZoomMarginPx .. ZoomMarginPx + cropW)
        int srcStride = scaleMap.PhysicalWidth * 4;
        int dstStride = outW * 4;
        int rowBytes = cropW * 4;

        for (int y = 0; y < cropH; y++)
        {
            int srcOffset = (cropTop + y) * srcStride + cropLeft * 4;
            int dstOffset = (ZoomMarginPx + y) * dstStride + ZoomMarginPx * 4;
            Buffer.BlockCopy(native, srcOffset, outBgra, dstOffset, rowBytes);
        }

        // Draw crisp 1px border around interior crop
        DrawRectBorder(outBgra, outW, outH, ZoomMarginPx - 1, ZoomMarginPx - 1, cropW + 2, cropH + 2, 0x78, 0x65, 0x48);

        int physAbsLeft = scaleMap.OriginX + cropLeft;
        int physAbsTop = scaleMap.OriginY + cropTop;
        var (mLeftD, mTopD) = scaleMap.PhysicalToModelPoint(physAbsLeft, physAbsTop);
        var (mRightD, mBottomD) = scaleMap.PhysicalToModelPoint(physAbsLeft + cropW, physAbsTop + cropH);

        int mLeft = (int)Math.Round(mLeftD);
        int mTop = (int)Math.Round(mTopD);
        int mRight = (int)Math.Round(mRightD);
        int mBottom = (int)Math.Round(mBottomD);

        // Stamp model-space X ticks along top and bottom margins every 40 model units
        int xStep = (mRight - mLeft) > 360 ? 50 : 40;
        int firstTickX = ((mLeft + xStep - 1) / xStep) * xStep;
        for (int mx = firstTickX; mx <= mRight; mx += xStep)
        {
            var (tickAbsPx, _) = scaleMap.ModelToPhysical(mx, modelCenterY);
            int ix = ZoomMarginPx + (tickAbsPx - physAbsLeft);
            if (ix < ZoomMarginPx + 4 || ix > ZoomMarginPx + cropW - 4)
            {
                continue;
            }

            // Tick marks pointing inward from outer frame (never touching interior UI pixels)
            for (int ty = ZoomMarginPx - 5; ty < ZoomMarginPx - 1; ty++)
            {
                SetPixel(outBgra, outW, outH, ix, ty, 0xF8, 0xBD, 0x38);
            }
            for (int ty = ZoomMarginPx + cropH + 1; ty <= ZoomMarginPx + cropH + 4; ty++)
            {
                SetPixel(outBgra, outW, outH, ix, ty, 0xF8, 0xBD, 0x38);
            }

            string label = mx.ToString();
            int labelX = ix - (label.Length * 6) / 2;
            DrawDigits(outBgra, outW, outH, label, labelX, 6, 0xF8, 0xFA, 0xFC);
            DrawDigits(outBgra, outW, outH, label, labelX, ZoomMarginPx + cropH + 8, 0xF8, 0xFA, 0xFC);
        }

        // Stamp model-space Y ticks along left and right margins every 30 model units
        int yStep = (mBottom - mTop) > 260 ? 40 : 25;
        int firstTickY = ((mTop + yStep - 1) / yStep) * yStep;
        for (int my = firstTickY; my <= mBottom; my += yStep)
        {
            var (_, tickAbsPy) = scaleMap.ModelToPhysical(modelCenterX, my);
            int iy = ZoomMarginPx + (tickAbsPy - physAbsTop);
            if (iy < ZoomMarginPx + 6 || iy > ZoomMarginPx + cropH - 6)
            {
                continue;
            }

            for (int tx = ZoomMarginPx - 5; tx < ZoomMarginPx - 1; tx++)
            {
                SetPixel(outBgra, outW, outH, tx, iy, 0xF8, 0xBD, 0x38);
            }
            for (int tx = ZoomMarginPx + cropW + 1; tx <= ZoomMarginPx + cropW + 4; tx++)
            {
                SetPixel(outBgra, outW, outH, tx, iy, 0xF8, 0xBD, 0x38);
            }

            string label = my.ToString();
            int leftLabelX = Math.Max(1, ZoomMarginPx - 6 - label.Length * 6);
            DrawDigits(outBgra, outW, outH, label, leftLabelX, iy - 3, 0xF8, 0xFA, 0xFC);
            DrawDigits(outBgra, outW, outH, label, ZoomMarginPx + cropW + 6, iy - 3, 0xF8, 0xFA, 0xFC);
        }

        // Also mark exact proposed center (modelCenterX, modelCenterY) with bright amber triangles on the 4 outer borders
        int propX = Math.Clamp(ZoomMarginPx + (localCx - cropLeft), ZoomMarginPx, ZoomMarginPx + cropW - 1);
        int propY = Math.Clamp(ZoomMarginPx + (localCy - cropTop), ZoomMarginPx, ZoomMarginPx + cropH - 1);
        DrawBorderMarkerTriangle(outBgra, outW, outH, propX, propY, cropW, cropH);

        byte[] jpeg = EncodeJpeg(outBgra, outW, outH, Math.Max(85, _jpegQuality));
        return new NativeZoomCrop
        {
            JpegBytes = jpeg,
            Base64Jpeg = Convert.ToBase64String(jpeg),
            PhysicalLeft = physAbsLeft,
            PhysicalTop = physAbsTop,
            PhysicalWidth = cropW,
            PhysicalHeight = cropH,
            ModelLeft = mLeft,
            ModelTop = mTop,
            ModelRight = mRight,
            ModelBottom = mBottom
        };
    }

    /// <summary>
    /// Fast pixel-diff check across BGRA buffers.
    /// Returns the fraction [0.0 .. 1.0] of pixels whose Manhattan RGB delta exceeds channelDeltaThreshold.
    /// </summary>
    public static double ComputePixelDiffRatio(
        ReadOnlySpan<byte> previousBgra,
        ReadOnlySpan<byte> currentBgra,
        int channelDeltaThreshold = 28)
    {
        if (previousBgra.Length != currentBgra.Length || previousBgra.Length < 4)
        {
            return 1.0;
        }

        int totalPixels = previousBgra.Length / 4;
        int changedPixels = 0;

        for (int i = 0; i <= previousBgra.Length - 4; i += 4)
        {
            int db = Math.Abs(currentBgra[i] - previousBgra[i]);
            int dg = Math.Abs(currentBgra[i + 1] - previousBgra[i + 1]);
            int dr = Math.Abs(currentBgra[i + 2] - previousBgra[i + 2]);

            if (db + dg + dr > channelDeltaThreshold)
            {
                changedPixels++;
            }
        }

        return (double)changedPixels / totalPixels;
    }

    /// <summary>
    /// Waits after an input action until 3 consecutive 100ms caret-filtered samples are stable,
    /// with a 150ms minimum wait and a hard cap (default 2.4s) so animated spinners never block indefinitely.
    /// </summary>
    public async Task<UiSettleResult> WaitForUiSettleDetailedAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0020)
    {
        var sw = Stopwatch.StartNew();
        int minDelay = Math.Max(150, initialDelayMs);
        int hardCapMs = Math.Clamp(maxWaitMs, minDelay + 250, 4000);

        await Task.Delay(minDelay, cancellationToken);

        var scaleMap = GetCurrentScaleMap();
        byte[] prev = CaptureRectBgra(
            scaleMap.OriginX,
            scaleMap.OriginY,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight,
            scaleMap.TargetWidth,
            scaleMap.TargetHeight);

        int consecutiveStable = 0;
        double lastDiff = 1.0;

        while (sw.ElapsedMilliseconds < hardCapMs)
        {
            await Task.Delay(100, cancellationToken);

            byte[] curr = CaptureRectBgra(
                scaleMap.OriginX,
                scaleMap.OriginY,
                scaleMap.PhysicalWidth,
                scaleMap.PhysicalHeight,
                scaleMap.TargetWidth,
                scaleMap.TargetHeight);

            lastDiff = ComputeCaretFilteredFrameDiffRatio(prev, curr, scaleMap.TargetWidth, scaleMap.TargetHeight);
            prev = curr;

            if (lastDiff <= settleThreshold)
            {
                consecutiveStable++;
                if (consecutiveStable >= 3)
                {
                    return new UiSettleResult(lastDiff, Settled: true, (int)sw.ElapsedMilliseconds);
                }
            }
            else
            {
                consecutiveStable = 0;
            }
        }

        return new UiSettleResult(lastDiff, Settled: consecutiveStable >= 2, (int)sw.ElapsedMilliseconds);
    }

    public async Task<double> WaitForUiSettleAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0020)
    {
        var res = await WaitForUiSettleDetailedAsync(initialDelayMs, maxWaitMs, cancellationToken, settleThreshold);
        return res.ResidualDiff;
    }

    public static (int Left, int Top, int Width, int Height, int EdgePixels) SelectStructuralPatchRect(
        byte[] nativeBgra,
        int fullWidth,
        int fullHeight,
        int centerX,
        int centerY)
    {
        ReadOnlySpan<(int W, int H)> sizes =
        [
            (160, 120),
            (300, 210),
            (440, 300)
        ];

        (int Left, int Top, int W, int H, int Edges) chosen = (0, 0, Math.Min(160, fullWidth), Math.Min(120, fullHeight), 0);

        foreach (var (rw, rh) in sizes)
        {
            int w = Math.Min(rw, fullWidth);
            int h = Math.Min(rh, fullHeight);
            int left = Math.Clamp(centerX - w / 2, 0, Math.Max(0, fullWidth - w));
            int top = Math.Clamp(centerY - h / 2, 0, Math.Max(0, fullHeight - h));
            int edgePixels = CountEdgePixelsFullLattice(nativeBgra, fullWidth, left, top, w, h);
            chosen = (left, top, w, h, edgePixels);

            // Require at least ~420 structural edge pixels (e.g. a full horizontal border + label edges) before stopping expansion.
            if (edgePixels >= 420)
            {
                return chosen;
            }
        }

        return chosen;
    }

    public static byte[] ExtractSubRectBgra(
        byte[] fullBgra,
        int fullWidth,
        int left,
        int top,
        int width,
        int height)
    {
        byte[] patch = new byte[width * height * 4];
        int srcStride = fullWidth * 4;
        int dstStride = width * 4;

        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(fullBgra, (top + y) * srcStride + left * 4, patch, y * dstStride, dstStride);
        }

        return patch;
    }

    /// <summary>
    /// Full 1px-stride gradient edge count so 1px horizontal/vertical borders at odd or even offsets are never missed.
    /// </summary>
    public static int CountEdgePixelsFullLattice(
        byte[] bgra,
        int fullWidth,
        int left,
        int top,
        int width,
        int height)
    {
        if (width < 4 || height < 4)
        {
            return 0;
        }

        int stride = fullWidth * 4;
        int edges = 0;

        for (int y = top; y < top + height - 1; y++)
        {
            int row = y * stride;
            int nextRow = (y + 1) * stride;
            for (int x = left; x < left + width - 1; x++)
            {
                int idx = row + x * 4;
                int idxR = idx + 4;
                int idxD = nextRow + x * 4;

                int lum = bgra[idx] + bgra[idx + 1] * 2 + bgra[idx + 2];
                int lumR = bgra[idxR] + bgra[idxR + 1] * 2 + bgra[idxR + 2];
                int lumD = bgra[idxD] + bgra[idxD + 1] * 2 + bgra[idxD + 2];

                if (Math.Abs(lumR - lum) + Math.Abs(lumD - lum) > 80)
                {
                    edges++;
                }
            }
        }

        return edges;
    }

    /// <summary>
    /// Returns (AreaDrift, StructureDrift, ChangedPixels) between two equal-sized patch buffers while ignoring
    /// isolated vertical blinking carets (<=5px wide and <=56px tall, covering up to 225% DPI).
    /// StructureDrift normalizes changed pixels against 2 * baselineEdgePixels so patch expansion never dilutes 1px border shifts!
    /// </summary>
    public static (double AreaDrift, double StructureDrift, int ChangedPixels) ComputeStructuralPatchDrift(
        byte[] prevPatchBgra,
        byte[] currPatchBgra,
        int patchWidth,
        int patchHeight,
        int baselineEdgePixels,
        int channelDeltaThreshold = 32)
    {
        if (prevPatchBgra.Length != currPatchBgra.Length || patchWidth <= 0 || patchHeight <= 0)
        {
            return (1.0, 1.0, patchWidth * patchHeight);
        }

        int stride = patchWidth * 4;
        int changed = 0;
        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = int.MaxValue, maxY = int.MinValue;

        for (int y = 0; y < patchHeight; y++)
        {
            int row = y * stride;
            for (int x = 0; x < patchWidth; x++)
            {
                int idx = row + x * 4;
                int diff = Math.Abs(currPatchBgra[idx] - prevPatchBgra[idx])
                         + Math.Abs(currPatchBgra[idx + 1] - prevPatchBgra[idx + 1])
                         + Math.Abs(currPatchBgra[idx + 2] - prevPatchBgra[idx + 2]);

                if (diff > channelDeltaThreshold)
                {
                    changed++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (changed == 0 || ((maxX - minX) <= 5 && (maxY - minY) <= 56))
        {
            return (0.0, 0.0, 0);
        }

        double areaDrift = (double)changed / (patchWidth * patchHeight);
        double structureDenom = Math.Max(240.0, 2.0 * baselineEdgePixels);
        double structureDrift = changed / structureDenom;
        return (areaDrift, structureDrift, changed);
    }

    /// <summary>
    /// Computes changed-pixel fraction over a native-resolution sub-rectangle while ignoring
    /// <=4px-wide, <=46px-tall vertical blinking caret artefacts.
    /// </summary>
    public static double ComputePatchDiffCaretFiltered(
        byte[] prevNativeBgra,
        byte[] currNativeBgra,
        int fullWidth,
        int patchLeft,
        int patchTop,
        int patchWidth,
        int patchHeight,
        int channelDeltaThreshold = 32)
    {
        if (prevNativeBgra.Length != currNativeBgra.Length || patchWidth <= 0 || patchHeight <= 0)
        {
            return 1.0;
        }

        int stride = fullWidth * 4;
        int changed = 0;
        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = int.MaxValue, maxY = int.MinValue;

        for (int dy = 0; dy < patchHeight; dy++)
        {
            int rowOffset = (patchTop + dy) * stride;
            for (int dx = 0; dx < patchWidth; dx++)
            {
                int idx = rowOffset + (patchLeft + dx) * 4;
                int diff = Math.Abs(currNativeBgra[idx] - prevNativeBgra[idx])
                         + Math.Abs(currNativeBgra[idx + 1] - prevNativeBgra[idx + 1])
                         + Math.Abs(currNativeBgra[idx + 2] - prevNativeBgra[idx + 2]);

                if (diff > channelDeltaThreshold)
                {
                    changed++;
                    if (dx < minX) minX = dx;
                    if (dx > maxX) maxX = dx;
                    if (dy < minY) minY = dy;
                    if (dy > maxY) maxY = dy;
                }
            }
        }

        if (changed == 0)
        {
            return 0.0;
        }

        // Ignore isolated vertical text-caret blink (<= 4px wide and <= 46px tall).
        if ((maxX - minX) <= 4 && (maxY - minY) <= 46)
        {
            return 0.0;
        }

        return (double)changed / (patchWidth * patchHeight);
    }

    private static double ComputeCaretFilteredFrameDiffRatio(
        byte[] prevBgra,
        byte[] currBgra,
        int width,
        int height,
        int channelDeltaThreshold = 28)
    {
        if (prevBgra.Length != currBgra.Length || prevBgra.Length != width * height * 4)
        {
            return 1.0;
        }

        int changed = 0;
        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = int.MaxValue, maxY = int.MinValue;
        int stride = width * 4;

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int idx = row + x * 4;
                int diff = Math.Abs(currBgra[idx] - prevBgra[idx])
                         + Math.Abs(currBgra[idx + 1] - prevBgra[idx + 1])
                         + Math.Abs(currBgra[idx + 2] - prevBgra[idx + 2]);

                if (diff > channelDeltaThreshold)
                {
                    changed++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (changed == 0)
        {
            return 0.0;
        }

        if ((maxX - minX) <= 3 && (maxY - minY) <= 34)
        {
            return 0.0;
        }

        return (double)changed / (width * height);
    }

    private static (byte[] NativeBgra, byte[] ScaledBgra) CaptureNativeAndScaledBgra(ScreenScaleMap scaleMap)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr nativeMemDc = IntPtr.Zero;
        IntPtr nativeDib = IntPtr.Zero;
        IntPtr oldNativeObj = IntPtr.Zero;

        IntPtr scaledMemDc = IntPtr.Zero;
        IntPtr scaledDib = IntPtr.Zero;
        IntPtr oldScaledObj = IntPtr.Zero;

        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("GetDC(IntPtr.Zero) failed.");
            }

            // 1. Capture 1:1 physical screen pixels once
            nativeMemDc = NativeMethods.CreateCompatibleDC(screenDc);
            var nativeBmi = CreateTopDownBmi(scaleMap.PhysicalWidth, scaleMap.PhysicalHeight);
            nativeDib = NativeMethods.CreateDIBSection(
                nativeMemDc,
                ref nativeBmi,
                NativeMethods.DIB_RGB_COLORS,
                out IntPtr nativeBits,
                IntPtr.Zero,
                0);

            if (nativeDib == IntPtr.Zero || nativeBits == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateDIBSection (native) failed.");
            }

            oldNativeObj = NativeMethods.SelectObject(nativeMemDc, nativeDib);
            bool okNative = NativeMethods.BitBlt(
                nativeMemDc,
                0,
                0,
                scaleMap.PhysicalWidth,
                scaleMap.PhysicalHeight,
                screenDc,
                scaleMap.OriginX,
                scaleMap.OriginY,
                NativeMethods.SRCCOPY);

            if (!okNative)
            {
                int err = Marshal.GetLastWin32Error();
                ThrowCaptureFailure("Native screen BitBlt", err, scaleMap.OriginX, scaleMap.OriginY, scaleMap.PhysicalWidth, scaleMap.PhysicalHeight);
            }

            byte[] nativeBuffer = new byte[scaleMap.PhysicalWidth * scaleMap.PhysicalHeight * 4];
            Marshal.Copy(nativeBits, nativeBuffer, 0, nativeBuffer.Length);

            if (scaleMap.TargetWidth == scaleMap.PhysicalWidth && scaleMap.TargetHeight == scaleMap.PhysicalHeight)
            {
                byte[] clone = new byte[nativeBuffer.Length];
                Buffer.BlockCopy(nativeBuffer, 0, clone, 0, nativeBuffer.Length);
                return (nativeBuffer, clone);
            }

            // 2. Halftone downscale from nativeMemDc -> scaledMemDc so both representations are from the exact same instant
            scaledMemDc = NativeMethods.CreateCompatibleDC(screenDc);
            var scaledBmi = CreateTopDownBmi(scaleMap.TargetWidth, scaleMap.TargetHeight);
            scaledDib = NativeMethods.CreateDIBSection(
                scaledMemDc,
                ref scaledBmi,
                NativeMethods.DIB_RGB_COLORS,
                out IntPtr scaledBits,
                IntPtr.Zero,
                0);

            if (scaledDib == IntPtr.Zero || scaledBits == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateDIBSection (scaled) failed.");
            }

            oldScaledObj = NativeMethods.SelectObject(scaledMemDc, scaledDib);
            NativeMethods.SetStretchBltMode(scaledMemDc, NativeMethods.HALFTONE);
            NativeMethods.SetBrushOrgEx(scaledMemDc, 0, 0, IntPtr.Zero);

            bool okScaled = NativeMethods.StretchBlt(
                scaledMemDc,
                0,
                0,
                scaleMap.TargetWidth,
                scaleMap.TargetHeight,
                nativeMemDc,
                0,
                0,
                scaleMap.PhysicalWidth,
                scaleMap.PhysicalHeight,
                NativeMethods.SRCCOPY);

            if (!okScaled)
            {
                throw new InvalidOperationException("Scaled StretchBlt failed.");
            }

            byte[] scaledBuffer = new byte[scaleMap.TargetWidth * scaleMap.TargetHeight * 4];
            Marshal.Copy(scaledBits, scaledBuffer, 0, scaledBuffer.Length);
            return (nativeBuffer, scaledBuffer);
        }
        finally
        {
            if (oldScaledObj != IntPtr.Zero && scaledMemDc != IntPtr.Zero)
                NativeMethods.SelectObject(scaledMemDc, oldScaledObj);
            if (scaledDib != IntPtr.Zero)
                NativeMethods.DeleteObject(scaledDib);
            if (scaledMemDc != IntPtr.Zero)
                NativeMethods.DeleteDC(scaledMemDc);

            if (oldNativeObj != IntPtr.Zero && nativeMemDc != IntPtr.Zero)
                NativeMethods.SelectObject(nativeMemDc, oldNativeObj);
            if (nativeDib != IntPtr.Zero)
                NativeMethods.DeleteObject(nativeDib);
            if (nativeMemDc != IntPtr.Zero)
                NativeMethods.DeleteDC(nativeMemDc);

            if (screenDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static byte[] CaptureRectBgra(
        int srcX,
        int srcY,
        int srcW,
        int srcH,
        int dstW,
        int dstH)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("GetDC(IntPtr.Zero) failed.");
            }

            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateCompatibleDC failed.");
            }

            var bmi = CreateTopDownBmi(dstW, dstH);
            hDib = NativeMethods.CreateDIBSection(
                memDc,
                ref bmi,
                NativeMethods.DIB_RGB_COLORS,
                out IntPtr bitsPtr,
                IntPtr.Zero,
                0);

            if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateDIBSection failed.");
            }

            oldObj = NativeMethods.SelectObject(memDc, hDib);
            if (srcW != dstW || srcH != dstH)
            {
                NativeMethods.SetStretchBltMode(memDc, NativeMethods.HALFTONE);
                NativeMethods.SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);
            }

            if (!NativeMethods.StretchBlt(memDc, 0, 0, dstW, dstH, screenDc, srcX, srcY, srcW, srcH, NativeMethods.SRCCOPY))
            {
                int err = Marshal.GetLastWin32Error();
                ThrowCaptureFailure("StretchBlt capture", err, srcX, srcY, srcW, srcH);
            }
            byte[] buffer = new byte[dstW * dstH * 4];
            Marshal.Copy(bitsPtr, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                NativeMethods.SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero)
                NativeMethods.DeleteObject(hDib);
            if (memDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void ThrowCaptureFailure(string op, int win32Error, int x, int y, int w, int h)
    {
        bool isRemote = NativeMethods.GetSystemMetrics(NativeMethods.SM_REMOTESESSION) != 0;
        if (win32Error == 6) // ERROR_INVALID_HANDLE when RDP display is disconnected or workstation locked
        {
            string context = isRemote
                ? "Remote Desktop session display is currently disconnected or minimized"
                : "Windows desktop display is currently locked or on a secure UAC prompt";
            throw new DisplaySurfaceUnavailableException(
                $"Screen capture unavailable ({context}; GDI error 6 on {w}×{h}). Keep the active desktop window connected while Navigator runs.");
        }

        throw new InvalidOperationException($"{op} failed (Win32 error={win32Error}, origin=({x},{y}), size={w}×{h}).");
    }

    private static NativeMethods.BITMAPINFO CreateTopDownBmi(int width, int height) =>
        new()
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB scanline order
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
                biSizeImage = (uint)(width * height * 4)
            }
        };

    private static byte[] EncodeJpeg(byte[] bgraPixels, int width, int height, int quality)
    {
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgr32,
            null,
            bgraPixels,
            width * 4);
        bitmap.Freeze();

        var encoder = new JpegBitmapEncoder
        {
            QualityLevel = quality
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var ms = new MemoryStream(capacity: 192 * 1024);
        encoder.Save(ms);
        return ms.ToArray();
    }

    // Minimal thread-safe 5x7 bitmap digit renderer for outer zoom-crop margin coordinate rulers
    private static readonly byte[][] DigitGlyphs5x7 =
    [
        [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E], // 0
        [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E], // 1
        [0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F], // 2
        [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E], // 3
        [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02], // 4
        [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E], // 5
        [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E], // 6
        [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08], // 7
        [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E], // 8
        [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C]  // 9
    ];

    private static void DrawDigits(byte[] bgra, int w, int h, string digits, int startX, int startY, byte r, byte g, byte b)
    {
        int cx = startX;
        foreach (char c in digits)
        {
            if (c is >= '0' and <= '9')
            {
                byte[] glyph = DigitGlyphs5x7[c - '0'];
                for (int gy = 0; gy < 7; gy++)
                {
                    byte rowMask = glyph[gy];
                    for (int gx = 0; gx < 5; gx++)
                    {
                        if ((rowMask & (1 << (4 - gx))) != 0)
                        {
                            SetPixel(bgra, w, h, cx + gx, startY + gy, b, g, r);
                        }
                    }
                }
            }

            cx += 6;
        }
    }

    private static void DrawRectBorder(byte[] bgra, int w, int h, int x, int y, int rw, int rh, byte b, byte g, byte r)
    {
        for (int ix = x; ix < x + rw; ix++)
        {
            SetPixel(bgra, w, h, ix, y, b, g, r);
            SetPixel(bgra, w, h, ix, y + rh - 1, b, g, r);
        }

        for (int iy = y; iy < y + rh; iy++)
        {
            SetPixel(bgra, w, h, x, iy, b, g, r);
            SetPixel(bgra, w, h, x + rw - 1, iy, b, g, r);
        }
    }

    private static void DrawBorderMarkerTriangle(byte[] bgra, int w, int h, int propX, int propY, int cropW, int cropH)
    {
        // Amber marker (#FBBF24 -> B=0x24, G=0xBF, R=0xFB) exclusively in outer margin pointing at proposed target
        for (int d = 0; d < 4; d++)
        {
            for (int span = -d; span <= d; span++)
            {
                SetPixel(bgra, w, h, propX + span, ZoomMarginPx - 2 - d, 0x24, 0xBF, 0xFB);
                SetPixel(bgra, w, h, propX + span, ZoomMarginPx + cropH + 1 + d, 0x24, 0xBF, 0xFB);
                SetPixel(bgra, w, h, ZoomMarginPx - 2 - d, propY + span, 0x24, 0xBF, 0xFB);
                SetPixel(bgra, w, h, ZoomMarginPx + cropW + 1 + d, propY + span, 0x24, 0xBF, 0xFB);
            }
        }
    }

    private static void SetPixel(byte[] bgra, int w, int h, int x, int y, byte b, byte g, byte r)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h)
        {
            return;
        }

        int idx = (y * w + x) * 4;
        bgra[idx] = b;
        bgra[idx + 1] = g;
        bgra[idx + 2] = r;
        bgra[idx + 3] = 0xFF;
    }
}
