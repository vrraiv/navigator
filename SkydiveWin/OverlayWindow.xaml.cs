using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class OverlayWindow : Window, IOverlayPresenter
{
    private IntPtr _hwnd;
    private AgentRunState _currentState = AgentRunState.Idle;
    private readonly DispatcherTimer _toastTimer;

    public OverlayWindow()
    {
        InitializeComponent();
        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };
        Loaded += OnLoaded;
        Closed += OnClosed;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public IntPtr Handle => _hwnd;

    /// <summary>
    /// Verifies that WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW are active on the native HWND.
    /// </summary>
    public bool IsClickThroughEnabled
    {
        get
        {
            if (_hwnd == IntPtr.Zero)
            {
                return false;
            }

            long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            const long required = NativeMethods.WS_EX_LAYERED
                                | NativeMethods.WS_EX_TRANSPARENT
                                | NativeMethods.WS_EX_TOOLWINDOW;
            return (exStyle & required) == required;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Apply click-through, non-activating, tool-window styles so the overlay
        // never appears in Alt+Tab, never steals focus, and passes all mouse clicks through.
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_LAYERED
                 | NativeMethods.WS_EX_TRANSPARENT
                 | NativeMethods.WS_EX_TOOLWINDOW
                 | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        // Exclude the overlay itself from screen captures so Claude sees clean desktop pixels.
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

        FitToPrimaryMonitorPhysical();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FitToPrimaryMonitorPhysical();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(FitToPrimaryMonitorPhysical);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    public void FitToPrimaryMonitorPhysical()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var bounds = GetPrimaryMonitorPhysicalBounds();
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    internal static NativeMethods.RECT GetPrimaryMonitorPhysicalBounds()
    {
        IntPtr hMonitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = 0, Y = 0 },
            NativeMethods.MONITOR_DEFAULTTOPRIMARY);

        var info = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };

        if (hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(hMonitor, ref info))
        {
            return info.rcMonitor;
        }

        return new NativeMethods.RECT
        {
            Left = 0,
            Top = 0,
            Right = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN),
            Bottom = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN)
        };
    }

    public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => UpdateStatus(state, sessionCostUsd, isDryRun));
            return;
        }

        _currentState = state;

        string label = state switch
        {
            AgentRunState.Listening => "Listening",
            AgentRunState.Transcribing => "Transcribing",
            AgentRunState.Thinking => "Thinking",
            AgentRunState.Clicking => isDryRun ? "Clicking (Dry)" : "Clicking",
            AgentRunState.Typing => isDryRun ? "Typing (Dry)" : "Typing",
            AgentRunState.Scrolling => isDryRun ? "Scrolling (Dry)" : "Scrolling",
            AgentRunState.Annotating => "Annotating",
            AgentRunState.RunningCommand => isDryRun ? "Command (Dry)" : "Running command",
            AgentRunState.Waiting => "Waiting",
            AgentRunState.Stopped => "Stopped",
            _ => "Idle"
        };

        Color dotColor = state switch
        {
            AgentRunState.Listening => Color.FromRgb(0xF4, 0x3F, 0x5E),      // Rose / recording red
            AgentRunState.Transcribing => Color.FromRgb(0xF5, 0x9E, 0x0B),   // Amber / transcribing
            AgentRunState.Thinking => Color.FromRgb(0x38, 0xBD, 0xF8),       // Sky blue
            AgentRunState.Clicking => isDryRun
                ? Color.FromRgb(0xFB, 0x92, 0x3C)                            // Orange for dry run
                : Color.FromRgb(0x22, 0xD3, 0xEE),                           // Cyan
            AgentRunState.Typing => Color.FromRgb(0x34, 0xD3, 0x99),         // Emerald
            AgentRunState.Scrolling => Color.FromRgb(0xA7, 0x8B, 0xFA),      // Violet
            AgentRunState.Annotating => Color.FromRgb(0xFB, 0xBF, 0x24),     // Amber
            AgentRunState.RunningCommand => Color.FromRgb(0x81, 0x8C, 0xF8), // Indigo
            AgentRunState.Waiting => Color.FromRgb(0x94, 0xA3, 0xB8),        // Slate
            AgentRunState.Stopped => Color.FromRgb(0xF8, 0x71, 0x71),        // Red
            _ => Color.FromRgb(0x64, 0x74, 0x8B)                             // Muted gray
        };

        StatusStateText.Text = label;
        StatusDot.Fill = new SolidColorBrush(dotColor);
        StatusCostText.Text = $"${sessionCostUsd:F4}";
    }

    public void UpdateListeningLevel(double level)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => UpdateListeningLevel(level));
            return;
        }

        if (_currentState != AgentRunState.Listening)
        {
            return;
        }

        string meter = level switch
        {
            >= 0.65 => "Listening ▂▄▆",
            >= 0.30 => "Listening ▂▄",
            >= 0.08 => "Listening ▂",
            _ => "Listening"
        };
        StatusStateText.Text = meter;
    }

    public void ClearAnnotations()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ClearAnnotations);
            return;
        }

        AnnotationCanvas.Children.Clear();
        ActionHudBorder.Visibility = Visibility.Collapsed;
    }

    public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowActionHud(actionText, accent));
            return;
        }

        if (string.IsNullOrWhiteSpace(actionText))
        {
            ActionHudBorder.Visibility = Visibility.Collapsed;
            return;
        }

        Color color = GetAccentColor(accent);
        ActionHudDot.Fill = new SolidColorBrush(color);
        ActionHudBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, color.R, color.G, color.B));
        ActionHudText.Text = actionText.Length > 90 ? actionText[..87] + "..." : actionText;
        ActionHudBorder.Visibility = Visibility.Visible;
    }

    public void HideActionHud()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(HideActionHud);
            return;
        }

        ActionHudBorder.Visibility = Visibility.Collapsed;
    }

    public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowToast(title, message, accent, durationMs));
            return;
        }

        Color color = GetAccentColor(accent);
        ToastBorder.BorderBrush = new SolidColorBrush(color);
        ToastTitleText.Foreground = new SolidColorBrush(color);
        ToastTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Navigator" : title;
        ToastBodyText.Text = message.Length > 240 ? message[..237] + "..." : message;
        ToastBorder.Visibility = Visibility.Visible;

        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 1200, 12000));
        _toastTimer.Start();
    }

    public void ShowCursorTrail(
        int startPhysicalX,
        int startPhysicalY,
        int endPhysicalX,
        int endPhysicalY,
        int durationMs = 350)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowCursorTrail(startPhysicalX, startPhysicalY, endPhysicalX, endPhysicalY, durationMs));
            return;
        }

        Point start = PhysicalToCanvasDip(startPhysicalX, startPhysicalY);
        Point end = PhysicalToCanvasDip(endPhysicalX, endPhysicalY);

        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        if (dx * dx + dy * dy < 16 * 16)
        {
            return;
        }

        Color strokeColor = Color.FromRgb(0x38, 0xBD, 0xF8);
        var brush = new LinearGradientBrush(
            Color.FromArgb(0x20, strokeColor.R, strokeColor.G, strokeColor.B),
            Color.FromArgb(0xD8, strokeColor.R, strokeColor.G, strokeColor.B),
            start,
            end)
        {
            MappingMode = BrushMappingMode.Absolute
        };
        brush.Freeze();

        var line = new Line
        {
            X1 = start.X,
            Y1 = start.Y,
            X2 = end.X,
            Y2 = end.Y,
            Stroke = brush,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };

        AnnotationCanvas.Children.Add(line);
        ScheduleFadeAndRemove(line, Math.Clamp(durationMs, 200, 1200));
    }

    /// <summary>
    /// Draws an animated target ring and optional short label at physical screen coordinates (physicalX, physicalY).
    /// </summary>
    public void ShowTargetHighlight(
        int physicalX,
        int physicalY,
        string? label,
        OverlayAccent accent,
        int durationMs = 900)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowTargetHighlight(physicalX, physicalY, label, accent, durationMs));
            return;
        }

        Point dipCenter = PhysicalToCanvasDip(physicalX, physicalY);
        Color strokeColor = GetAccentColor(accent);
        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas
        {
            IsHitTestVisible = false
        };

        // Expanding ripple ring
        const double rippleStart = 20;
        const double rippleEnd = 68;
        var ripple = new Ellipse
        {
            Width = rippleStart,
            Height = rippleStart,
            Stroke = strokeBrush,
            StrokeThickness = 2.5,
            Opacity = 0.95,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        Canvas.SetLeft(ripple, dipCenter.X - rippleStart / 2);
        Canvas.SetTop(ripple, dipCenter.Y - rippleStart / 2);

        // Steady inner bullseye ring
        const double innerSize = 24;
        var innerRing = new Ellipse
        {
            Width = innerSize,
            Height = innerSize,
            Stroke = strokeBrush,
            StrokeThickness = 2.2,
            Fill = new SolidColorBrush(Color.FromArgb(0x2E, strokeColor.R, strokeColor.G, strokeColor.B)),
            Effect = new DropShadowEffect
            {
                Color = strokeColor,
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.8
            }
        };
        Canvas.SetLeft(innerRing, dipCenter.X - innerSize / 2);
        Canvas.SetTop(innerRing, dipCenter.Y - innerSize / 2);

        // Precision center dot
        const double dotSize = 6;
        var centerDot = new Ellipse
        {
            Width = dotSize,
            Height = dotSize,
            Fill = Brushes.White,
            Stroke = strokeBrush,
            StrokeThickness = 1.5
        };
        Canvas.SetLeft(centerDot, dipCenter.X - dotSize / 2);
        Canvas.SetTop(centerDot, dipCenter.Y - dotSize / 2);

        container.Children.Add(ripple);
        container.Children.Add(innerRing);
        container.Children.Add(centerDot);

        if (!string.IsNullOrWhiteSpace(label))
        {
            var badge = CreateLabelBadge(label!, strokeColor);
            badge.Measure(new Size(400, 100));
            double badgeW = badge.DesiredSize.Width;
            double badgeH = badge.DesiredSize.Height;

            double badgeLeft = Math.Clamp(
                dipCenter.X + 16,
                8,
                Math.Max(8, AnnotationCanvas.ActualWidth - badgeW - 8));
            double badgeTop = dipCenter.Y - badgeH - 12;
            if (badgeTop < 8)
            {
                badgeTop = dipCenter.Y + 16;
            }

            Canvas.SetLeft(badge, badgeLeft);
            Canvas.SetTop(badge, badgeTop);
            container.Children.Add(badge);
        }

        AnnotationCanvas.Children.Add(container);

        // Animate ripple size & position smoothly around dipCenter
        var duration = TimeSpan.FromMilliseconds(Math.Max(300, durationMs));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        ripple.BeginAnimation(WidthProperty, new DoubleAnimation(rippleStart, rippleEnd, duration) { EasingFunction = ease });
        ripple.BeginAnimation(HeightProperty, new DoubleAnimation(rippleStart, rippleEnd, duration) { EasingFunction = ease });
        ripple.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(dipCenter.X - rippleStart / 2, dipCenter.X - rippleEnd / 2, duration) { EasingFunction = ease });
        ripple.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(dipCenter.Y - rippleStart / 2, dipCenter.Y - rippleEnd / 2, duration) { EasingFunction = ease });
        ripple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0.0, duration) { EasingFunction = ease });

        ScheduleFadeAndRemove(container, durationMs);
    }

    /// <summary>
    /// Draws a bounding box with a short label at physical screen coordinates.
    /// </summary>
    public void ShowBoundingBox(
        int physicalX,
        int physicalY,
        int physicalWidth,
        int physicalHeight,
        string? label,
        OverlayAccent accent,
        int durationMs = 1500)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() =>
                ShowBoundingBox(physicalX, physicalY, physicalWidth, physicalHeight, label, accent, durationMs));
            return;
        }

        Point topLeft = PhysicalToCanvasDip(physicalX, physicalY);
        Point bottomRight = PhysicalToCanvasDip(
            physicalX + Math.Max(8, physicalWidth),
            physicalY + Math.Max(8, physicalHeight));

        double width = Math.Max(12, bottomRight.X - topLeft.X);
        double height = Math.Max(12, bottomRight.Y - topLeft.Y);

        Color strokeColor = GetAccentColor(accent);
        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas
        {
            IsHitTestVisible = false
        };

        var box = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(5),
            BorderBrush = strokeBrush,
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(0x22, strokeColor.R, strokeColor.G, strokeColor.B)),
            Effect = new DropShadowEffect
            {
                Color = strokeColor,
                BlurRadius = 8,
                ShadowDepth = 0,
                Opacity = 0.65
            }
        };
        Canvas.SetLeft(box, topLeft.X);
        Canvas.SetTop(box, topLeft.Y);
        container.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(label))
        {
            var badge = CreateLabelBadge(label!, strokeColor);
            badge.Measure(new Size(400, 100));
            double badgeH = badge.DesiredSize.Height;
            double badgeW = badge.DesiredSize.Width;

            double badgeLeft = Math.Clamp(
                topLeft.X,
                6,
                Math.Max(6, AnnotationCanvas.ActualWidth - badgeW - 6));
            double badgeTop = topLeft.Y - badgeH - 4;
            if (badgeTop < 6)
            {
                badgeTop = topLeft.Y + height + 4;
            }

            Canvas.SetLeft(badge, badgeLeft);
            Canvas.SetTop(badge, badgeTop);
            container.Children.Add(badge);
        }

        AnnotationCanvas.Children.Add(container);
        ScheduleFadeAndRemove(container, durationMs);
    }

    private static Border CreateLabelBadge(string text, Color accentColor)
    {
        string clean = text.Length > 48 ? text[..45] + "..." : text;
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(accentColor),
            BorderThickness = new Thickness(1.2),
            Child = new TextBlock
            {
                Text = clean,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private void ScheduleFadeAndRemove(UIElement element, int durationMs)
    {
        int holdMs = Math.Max(200, durationMs - 220);
        var fadeAnim = new DoubleAnimation
        {
            From = 1.0,
            To = 0.0,
            BeginTime = TimeSpan.FromMilliseconds(holdMs),
            Duration = TimeSpan.FromMilliseconds(220)
        };
        fadeAnim.Completed += (_, _) => AnnotationCanvas.Children.Remove(element);
        element.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private Point PhysicalToCanvasDip(int physicalX, int physicalY)
    {
        try
        {
            if (PresentationSource.FromVisual(this) is not null)
            {
                return PointFromScreen(new Point(physicalX, physicalY));
            }
        }
        catch
        {
            // Fall back to DPI scaling below if called before PresentationSource attaches.
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = GetPrimaryMonitorPhysicalBounds();
        return new Point(
            (physicalX - bounds.Left) / dpi.DpiScaleX,
            (physicalY - bounds.Top) / dpi.DpiScaleY);
    }

    private static Color GetAccentColor(OverlayAccent accent) => accent switch
    {
        OverlayAccent.Click => Color.FromRgb(0x38, 0xBD, 0xF8),       // Sky blue
        OverlayAccent.DoubleClick => Color.FromRgb(0xFB, 0xBF, 0x24), // Amber
        OverlayAccent.RightClick => Color.FromRgb(0xC0, 0x84, 0xFC),  // Purple
        OverlayAccent.TypeOrKey => Color.FromRgb(0x34, 0xD3, 0x99),   // Emerald
        OverlayAccent.Scroll => Color.FromRgb(0x81, 0x8C, 0xF8),      // Indigo
        OverlayAccent.Annotation => Color.FromRgb(0x22, 0xD3, 0xEE),  // Cyan
        OverlayAccent.DryRun => Color.FromRgb(0xFB, 0x92, 0x3C),      // Bright orange
        _ => Color.FromRgb(0x38, 0xBD, 0xF8)
    };
}
