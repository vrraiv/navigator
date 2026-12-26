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

public sealed class ScreenCaptureFrame
{
    public required byte[] JpegBytes { get; init; }
    public required string Base64Jpeg { get; init; }
    public required byte[] BgraPixels { get; init; }
    public required ScreenScaleMap ScaleMap { get; init; }
    public required double DiffFromPrevious { get; init; }
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Captures the primary display (or an arbitrary ScreenScaleMap region) via Win32 GDI Halftone StretchBlt
/// into an aspect-preserving top-down BGRA buffer, encodes to JPEG, tracks physical-to-model DPI scale factors,
/// and computes sub-millisecond pixel diffs.
/// </summary>
public sealed class ScreenCaptureService : IScreenCaptureService
{
    public const int DefaultMaxLongEdge = 1568;

    private readonly int _jpegQuality;
    private readonly int _maxLongEdge;
    private readonly object _frameLock = new();
    private byte[]? _previousBgra;

    public ScreenCaptureService(int jpegQuality = 75, int maxLongEdge = DefaultMaxLongEdge)
    {
        _jpegQuality = Math.Clamp(jpegQuality, 30, 95);
        _maxLongEdge = Math.Clamp(maxLongEdge, 960, 1568);
    }

    public int MaxLongEdge => _maxLongEdge;

    public ScreenScaleMap GetCurrentScaleMap()
    {
        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int physW = Math.Max(2, bounds.Width);
        int physH = Math.Max(2, bounds.Height);
        var (targetW, targetH) = ScreenScaleMap.ComputeTargetDimensions(physW, physH, _maxLongEdge);
        return new ScreenScaleMap(bounds.Left, bounds.Top, physW, physH, targetW, targetH);
    }

    public void ResetDiffBaseline()
    {
        lock (_frameLock)
        {
            _previousBgra = null;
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
            _previousBgra = frame.BgraPixels;
        }
    }

    public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true)
    {
        var scaleMap = GetCurrentScaleMap();
        return CaptureRegion(scaleMap, updateBaseline, encodeJpeg: true);
    }

    /// <summary>
    /// Captures any physical screen region described by scaleMap. When encodeJpeg is false,
    /// computes the pixel diff without spending CPU on JPEG encoding.
    /// </summary>
    public ScreenCaptureFrame CaptureRegion(
        ScreenScaleMap scaleMap,
        bool updateBaseline = false,
        bool encodeJpeg = true)
    {
        byte[] bgra = CaptureScaledBgra(scaleMap);

        double diff;
        lock (_frameLock)
        {
            diff = _previousBgra is not null && _previousBgra.Length == bgra.Length
                ? ComputePixelDiffRatio(_previousBgra, bgra)
                : 1.0;

            if (updateBaseline)
            {
                _previousBgra = bgra;
            }
        }

        byte[] jpeg = encodeJpeg
            ? EncodeJpeg(bgra, scaleMap.TargetWidth, scaleMap.TargetHeight, _jpegQuality)
            : Array.Empty<byte>();

        return new ScreenCaptureFrame
        {
            JpegBytes = jpeg,
            Base64Jpeg = jpeg.Length > 0 ? Convert.ToBase64String(jpeg) : string.Empty,
            BgraPixels = bgra,
            ScaleMap = scaleMap,
            DiffFromPrevious = diff
        };
    }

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
            ScaleMap = frame.ScaleMap,
            DiffFromPrevious = frame.DiffFromPrevious,
            CapturedAt = frame.CapturedAt
        };
    }

    /// <summary>
    /// Fast pixel-diff check across all captured BGRA pixels.
    /// Returns the fraction [0.0 .. 1.0] of pixels whose Manhattan RGB delta exceeds channelDeltaThreshold.
    /// </summary>
    public static double ComputePixelDiffRatio(
        ReadOnlySpan<byte> previousBgra,
        ReadOnlySpan<byte> currentBgra,
        int channelDeltaThreshold = 24)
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
    /// Waits briefly after an input action until consecutive frames stop changing (UI settled)
    /// or maxWaitMs elapses.
    /// </summary>
    public async Task<double> WaitForUiSettleAsync(
        int initialDelayMs,
        int maxWaitMs,
        CancellationToken cancellationToken,
        double settleThreshold = 0.0025)
    {
        if (initialDelayMs > 0)
        {
            await Task.Delay(initialDelayMs, cancellationToken);
        }

        var scaleMap = GetCurrentScaleMap();
        byte[] prev = CaptureScaledBgra(scaleMap);
        int elapsed = initialDelayMs;
        double lastDiff = 1.0;

        while (elapsed < maxWaitMs)
        {
            await Task.Delay(120, cancellationToken);
            elapsed += 120;

            byte[] curr = CaptureScaledBgra(scaleMap);
            lastDiff = ComputePixelDiffRatio(prev, curr);
            prev = curr;

            if (lastDiff <= settleThreshold)
            {
                break;
            }
        }

        return lastDiff;
    }

    private static byte[] CaptureScaledBgra(ScreenScaleMap scaleMap)
    {
        int dstW = Math.Max(2, scaleMap.TargetWidth);
        int dstH = Math.Max(2, scaleMap.TargetHeight);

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

            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = dstW,
                    biHeight = -dstH, // Negative height = top-down DIB scanline order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = (uint)(dstW * dstH * 4)
                }
            };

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

            NativeMethods.SetStretchBltMode(memDc, NativeMethods.HALFTONE);
            NativeMethods.SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);

            bool ok = NativeMethods.StretchBlt(
                memDc,
                0,
                0,
                dstW,
                dstH,
                screenDc,
                scaleMap.OriginX,
                scaleMap.OriginY,
                scaleMap.PhysicalWidth,
                scaleMap.PhysicalHeight,
                NativeMethods.SRCCOPY);

            if (!ok)
            {
                throw new InvalidOperationException("StretchBlt screen capture failed.");
            }

            byte[] buffer = new byte[dstW * dstH * 4];
            Marshal.Copy(bitsPtr, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memDc, oldObj);
            }

            if (hDib != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(hDib);
            }

            if (memDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memDc);
            }

            if (screenDc != IntPtr.Zero)
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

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
}
