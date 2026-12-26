using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SkydiveWin.Interop;

namespace SkydiveWin;

/// <summary>
/// Full-screen crosshair lasso selector that lets the user drag a screen area to focus Navigator's
/// attention and capture a crisp 1:1 crop without exposing any technical chrome.
/// </summary>
public partial class RegionSelectWindow : Window
{
    private IntPtr _hwnd;
    private bool _dragging;
    private Point _dragStartDip;
    private Rect _currentDipRect = Rect.Empty;

    internal NativeMethods.RECT? SelectedPhysicalRect { get; private set; }

    public RegionSelectWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

        FitToPrimaryMonitor();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FitToPrimaryMonitor();
        UpdateVeil(Rect.Empty);
        Activate();
        Focus();
    }

    private void FitToPrimaryMonitor()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            NativeMethods.SWP_SHOWWINDOW);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedPhysicalRect = null;
            DialogResult = false;
        }
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        SelectedPhysicalRect = null;
        DialogResult = false;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragStartDip = e.GetPosition(RootGrid);
        _currentDipRect = new Rect(_dragStartDip, new Size(0, 0));
        SelectionFrame.Visibility = Visibility.Visible;
        CaptureMouse();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Point now = e.GetPosition(RootGrid);
        double x = Math.Min(_dragStartDip.X, now.X);
        double y = Math.Min(_dragStartDip.Y, now.Y);
        double w = Math.Abs(now.X - _dragStartDip.X);
        double h = Math.Abs(now.Y - _dragStartDip.Y);

        _currentDipRect = new Rect(x, y, w, h);
        Canvas.SetLeft(SelectionFrame, x);
        Canvas.SetTop(SelectionFrame, y);
        SelectionFrame.Width = Math.Max(2, w);
        SelectionFrame.Height = Math.Max(2, h);

        UpdateVeil(_currentDipRect);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (_currentDipRect.Width < 16 || _currentDipRect.Height < 16)
        {
            SelectedPhysicalRect = null;
            DialogResult = false;
            return;
        }

        Point physTL = PointToScreen(new Point(_currentDipRect.Left, _currentDipRect.Top));
        Point physBR = PointToScreen(new Point(_currentDipRect.Right, _currentDipRect.Bottom));

        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int left = Math.Clamp((int)Math.Round(physTL.X), bounds.Left, bounds.Right - 24);
        int top = Math.Clamp((int)Math.Round(physTL.Y), bounds.Top, bounds.Bottom - 24);
        int right = Math.Clamp((int)Math.Round(physBR.X), left + 24, bounds.Right);
        int bottom = Math.Clamp((int)Math.Round(physBR.Y), top + 24, bounds.Bottom);

        SelectedPhysicalRect = new NativeMethods.RECT
        {
            Left = left,
            Top = top,
            Right = right,
            Bottom = bottom
        };
        DialogResult = true;
    }

    private void UpdateVeil(Rect cutout)
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        Geometry full = new RectangleGeometry(new Rect(0, 0, w, h));
        if (!cutout.IsEmpty && cutout.Width > 4 && cutout.Height > 4)
        {
            full = new CombinedGeometry(
                GeometryCombineMode.Exclude,
                full,
                new RectangleGeometry(cutout, 6, 6));
        }

        full.Freeze();
        VeilPath.Data = full;
    }
}
