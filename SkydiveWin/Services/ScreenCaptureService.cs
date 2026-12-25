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
/// Captures the primary display via Win32 GDI Halftone StretchBlt directly into a 1280x720 top-down BGRA buffer,
/// encodes to JPEG (quality ~75), tracks physical-to-model DPI scale factors, and computes sub-millisecond pixel diffs.
/// </summary>
public sealed class ScreenCaptureService
{
    public const int TargetWidth = 1280;
    public const int TargetHeight = 720;

    private readonly int _jpegQuality;
    private readonly object _frameLock = new();
    private byte[]? _previousBgra;

    public ScreenCaptureService(int jpegQuality = 75)
    {
        _jpegQuality = Math.Clamp(jpegQuality, 30, 95);
    }

    public ScreenScaleMap GetCurrentScaleMap()
    {
        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int physW = Math.Max(1, bounds.Width);
        int physH = Math.Max(1, bounds.Height);
        return new ScreenScaleMap(bounds.Left, bounds.Top, physW, physH, TargetWidth, TargetHeight);
    }

    public void ResetDiffBaseline()
    {
        lock (_frameLock)
        {
            _previousBgra = null;
        }
    }

    public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true)
    {
        var scaleMap = GetCurrentScaleMap();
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

        byte[] jpeg = EncodeJpeg(bgra, TargetWidth, TargetHeight, _jpegQuality);
        return new ScreenCaptureFrame
        {
            JpegBytes = jpeg,
            Base64Jpeg = Convert.ToBase64String(jpeg),
            BgraPixels = bgra,
            ScaleMap = scaleMap,
            DiffFromPrevious = diff
        };
    }

    /// <summary>
    /// Fast pixel-diff check across all 1280x720 BGRA pixels.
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
                    biWidth = TargetWidth,
                    biHeight = -TargetHeight, // Negative height = top-down DIB scanline order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = TargetWidth * TargetHeight * 4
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
                TargetWidth,
                TargetHeight,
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

            byte[] buffer = new byte[TargetWidth * TargetHeight * 4];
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

        using var ms = new MemoryStream(capacity: 128 * 1024);
        encoder.Save(ms);
        return ms.ToArray();
    }
}
