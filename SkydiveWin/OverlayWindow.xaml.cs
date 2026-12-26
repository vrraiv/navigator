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
    private sealed class PinnedAnnotationItem
    {
        public required string Id { get; init; }
        public required AnnotationStyle Style { get; init; }
        public required UIElement Visual { get; init; }
        public required TranslateTransform Transform { get; init; }
        public required IntPtr AnchorHwnd { get; init; }
        public int BaselineDeltaPhysicalX { get; init; }
        public int BaselineDeltaPhysicalY { get; init; }
        public Rect SpotlightDipRect { get; init; }
        public bool IsHiddenByAnchor { get; set; }
        public double OffsetDipX { get; set; }
        public double OffsetDipY { get; set; }
    }

    private const string AnchorOwnerKey = "overlay";

    private IntPtr _hwnd;
    private AgentRunState _currentState = AgentRunState.Idle;
    private readonly DispatcherTimer _toastTimer;
    private readonly WindowAnchorTracker _anchorTracker;
    private readonly bool _ownsAnchorTracker;
    private readonly List<PinnedAnnotationItem> _pinnedItems = new();
    private UIElement? _selectedRegionVisual;

    public event Action<int>? PersistentAnnotationCountChanged;

    public OverlayWindow(WindowAnchorTracker? sharedAnchorTracker = null)
    {
        InitializeComponent();
        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        _ownsAnchorTracker = sharedAnchorTracker is null;
        _anchorTracker = sharedAnchorTracker ?? new WindowAnchorTracker();
        _anchorTracker.WindowPositionChanged += OnAnchoredWindowPositionChanged;
        _anchorTracker.WindowClosed += OnAnchoredWindowClosed;

        Loaded += OnLoaded;
        Closed += OnClosed;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public IntPtr Handle => _hwnd;
    public int PersistentAnnotationCount => _pinnedItems.Count;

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

        // Exclude the overlay itself from screen captures so Navigator sees clean desktop pixels.
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

        FitToPrimaryMonitorPhysical();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FitToPrimaryMonitorPhysical();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            FitToPrimaryMonitorPhysical();
            RebuildSpotlightDimLayer();
        });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        _anchorTracker.WindowPositionChanged -= OnAnchoredWindowPositionChanged;
        _anchorTracker.WindowClosed -= OnAnchoredWindowClosed;
        _anchorTracker.UntrackOwner(AnchorOwnerKey);
        if (_ownsAnchorTracker)
        {
            _anchorTracker.Dispose();
        }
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

        if (state == AgentRunState.Idle)
        {
            StatusPill.Visibility = Visibility.Collapsed;
            return;
        }

        string label = state switch
        {
            AgentRunState.Listening => "Listening",
            AgentRunState.Transcribing => "Understanding...",
            AgentRunState.Thinking => isDryRun ? "Previewing..." : "Working...",
            AgentRunState.Clicking => isDryRun ? "Previewing click" : "Clicking",
            AgentRunState.Typing => isDryRun ? "Previewing input" : "Typing",
            AgentRunState.Scrolling => isDryRun ? "Previewing scroll" : "Scrolling",
            AgentRunState.Annotating => "Highlighting",
            AgentRunState.RunningCommand => isDryRun ? "Previewing action" : "Working...",
            AgentRunState.Waiting => "Waiting...",
            AgentRunState.Stopped => "Stopped",
            _ => "Ready"
        };

        Color dotColor = state switch
        {
            AgentRunState.Listening => Color.FromRgb(0xF4, 0x3F, 0x5E),      // Rose
            AgentRunState.Transcribing => Color.FromRgb(0xF5, 0x9E, 0x0B),   // Amber
            AgentRunState.Thinking => Color.FromRgb(0x38, 0xBD, 0xF8),       // Sky
            AgentRunState.Clicking => isDryRun
                ? Color.FromRgb(0xFB, 0x92, 0x3C)                            // Orange
                : Color.FromRgb(0x22, 0xD3, 0xEE),                           // Cyan
            AgentRunState.Typing => Color.FromRgb(0x34, 0xD3, 0x99),         // Emerald
            AgentRunState.Scrolling => Color.FromRgb(0xA7, 0x8B, 0xFA),      // Violet
            AgentRunState.Annotating => Color.FromRgb(0xFB, 0xBF, 0x24),     // Amber
            AgentRunState.RunningCommand => Color.FromRgb(0x81, 0x8C, 0xF8), // Indigo
            AgentRunState.Waiting => Color.FromRgb(0x94, 0xA3, 0xB8),        // Slate
            AgentRunState.Stopped => Color.FromRgb(0xF8, 0x71, 0x71),        // Red
            _ => Color.FromRgb(0x64, 0x74, 0x8B)
        };

        StatusStateText.Text = label;
        StatusDot.Fill = new SolidColorBrush(dotColor);
        StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, dotColor.R, dotColor.G, dotColor.B));
        StatusPill.Visibility = Visibility.Visible;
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

    /// <summary>
    /// Clears transient ripples, cursor trails, and HUD ticker while preserving pinned Phase 3 annotations.
    /// </summary>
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

    /// <summary>
    /// Clears all persistent (pinned) annotations and spotlight dimming, and detaches WinEvent hooks.
    /// </summary>
    public void ClearPersistentAnnotations()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ClearPersistentAnnotations);
            return;
        }

        foreach (var item in _pinnedItems)
        {
            PersistentAnnotationCanvas.Children.Remove(item.Visual);
        }

        _pinnedItems.Clear();
        _anchorTracker.UntrackOwner(AnchorOwnerKey);
        RebuildSpotlightDimLayer();
        NotifyPinCountChanged();
    }

    public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowSelectedRegionFrame(physicalLeft, physicalTop, physicalWidth, physicalHeight));
            return;
        }

        ClearSelectedRegionFrame();

        Point topLeft = PhysicalToCanvasDip(physicalLeft, physicalTop);
        Point bottomRight = PhysicalToCanvasDip(
            physicalLeft + Math.Max(8, physicalWidth),
            physicalTop + Math.Max(8, physicalHeight));

        double w = Math.Max(12, bottomRight.X - topLeft.X);
        double h = Math.Max(12, bottomRight.Y - topLeft.Y);

        var rect = new Rectangle
        {
            Width = w,
            Height = h,
            RadiusX = 6,
            RadiusY = 6,
            Stroke = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            StrokeThickness = 1.8,
            StrokeDashArray = new DoubleCollection { 6, 4 },
            Fill = new SolidColorBrush(Color.FromArgb(0x14, 0x38, 0xBD, 0xF8)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(rect, topLeft.X);
        Canvas.SetTop(rect, topLeft.Y);

        _selectedRegionVisual = rect;
        PersistentAnnotationCanvas.Children.Add(rect);
    }

    public void ClearSelectedRegionFrame()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ClearSelectedRegionFrame);
            return;
        }

        if (_selectedRegionVisual is not null)
        {
            PersistentAnnotationCanvas.Children.Remove(_selectedRegionVisual);
            _selectedRegionVisual = null;
        }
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
        ActionHudBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x77, color.R, color.G, color.B));
        ActionHudText.Text = actionText.Length > 86 ? actionText[..83] + "..." : actionText;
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
        ToastBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, color.R, color.G, color.B));
        ToastTitleText.Foreground = new SolidColorBrush(color);
        ToastTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Navigator" : title;
        ToastBodyText.Text = message.Length > 240 ? message[..237] + "..." : message;
        ToastBorder.Visibility = Visibility.Visible;

        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 1200, 12000));
        _toastTimer.Start();
    }

    public void ShowAnnotation(AnnotationSpec spec)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowAnnotation(spec));
            return;
        }

        Color strokeColor = GetAccentColor(spec.Accent);
        Canvas visual;
        Rect spotlightDipRect = Rect.Empty;

        switch (spec.Style)
        {
            case AnnotationStyle.Highlight:
                visual = BuildHighlightVisual(spec, strokeColor);
                break;
            case AnnotationStyle.Arrow:
                visual = BuildArrowVisual(spec, strokeColor);
                break;
            case AnnotationStyle.Callout:
                visual = BuildCalloutVisual(spec, strokeColor);
                break;
            case AnnotationStyle.Spotlight:
                (visual, spotlightDipRect) = BuildSpotlightVisual(spec, strokeColor);
                break;
            case AnnotationStyle.Box:
                visual = BuildBoxVisual(spec, strokeColor);
                break;
            default:
                visual = BuildTargetVisual(spec, strokeColor, animateRipple: !spec.Persist);
                break;
        }

        if (spec.Persist)
        {
            var transform = new TranslateTransform(0, 0);
            visual.RenderTransform = transform;

            IntPtr anchorRoot = IntPtr.Zero;
            int baseDx = 0;
            int baseDy = 0;
            if (spec.AnchorWindowHandle != IntPtr.Zero)
            {
                IntPtr root = NativeMethods.GetRootWindow(spec.AnchorWindowHandle);
                if (root != IntPtr.Zero && _anchorTracker.TrackWindow(root, out baseDx, out baseDy, AnchorOwnerKey))
                {
                    anchorRoot = root;
                }
            }

            PersistentAnnotationCanvas.Children.Add(visual);
            _pinnedItems.Add(new PinnedAnnotationItem
            {
                Id = spec.Id,
                Style = spec.Style,
                Visual = visual,
                Transform = transform,
                AnchorHwnd = anchorRoot,
                BaselineDeltaPhysicalX = baseDx,
                BaselineDeltaPhysicalY = baseDy,
                SpotlightDipRect = spotlightDipRect
            });

            if (spec.Style == AnnotationStyle.Spotlight)
            {
                RebuildSpotlightDimLayer();
            }

            NotifyPinCountChanged();
        }
        else
        {
            AnnotationCanvas.Children.Add(visual);
            ScheduleFadeAndRemove(visual, Math.Clamp(spec.DurationMs, 400, 10000));
        }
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

    public void ShowTargetHighlight(
        int physicalX,
        int physicalY,
        string? label,
        OverlayAccent accent,
        int durationMs = 900)
    {
        ShowAnnotation(new AnnotationSpec(
            Id: Guid.NewGuid().ToString("N"),
            Style: AnnotationStyle.Target,
            PhysicalX: physicalX,
            PhysicalY: physicalY,
            PhysicalWidth: 0,
            PhysicalHeight: 0,
            FromPhysicalX: null,
            FromPhysicalY: null,
            Label: label,
            Body: null,
            Accent: accent,
            Persist: false,
            DurationMs: durationMs,
            AnchorWindowHandle: IntPtr.Zero));
    }

    public void ShowBoundingBox(
        int physicalX,
        int physicalY,
        int physicalWidth,
        int physicalHeight,
        string? label,
        OverlayAccent accent,
        int durationMs = 1500)
    {
        ShowAnnotation(new AnnotationSpec(
            Id: Guid.NewGuid().ToString("N"),
            Style: AnnotationStyle.Box,
            PhysicalX: physicalX,
            PhysicalY: physicalY,
            PhysicalWidth: physicalWidth,
            PhysicalHeight: physicalHeight,
            FromPhysicalX: null,
            FromPhysicalY: null,
            Label: label,
            Body: null,
            Accent: accent,
            Persist: false,
            DurationMs: durationMs,
            AnchorWindowHandle: IntPtr.Zero));
    }

    private void OnAnchoredWindowPositionChanged(IntPtr hwnd, int deltaPhysicalX, int deltaPhysicalY, bool hidden)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnAnchoredWindowPositionChanged(hwnd, deltaPhysicalX, deltaPhysicalY, hidden));
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = Math.Max(0.5, dpi.DpiScaleX);
        double scaleY = Math.Max(0.5, dpi.DpiScaleY);
        bool spotlightChanged = false;

        foreach (var item in _pinnedItems)
        {
            if (item.AnchorHwnd != hwnd)
            {
                continue;
            }

            item.IsHiddenByAnchor = hidden;
            item.Visual.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            if (!hidden)
            {
                var (itemPxDx, itemPxDy) = WindowAnchorTracker.ComputeItemTranslation(
                    deltaPhysicalX,
                    deltaPhysicalY,
                    item.BaselineDeltaPhysicalX,
                    item.BaselineDeltaPhysicalY);
                double dxDip = itemPxDx / scaleX;
                double dyDip = itemPxDy / scaleY;
                item.OffsetDipX = dxDip;
                item.OffsetDipY = dyDip;
                item.Transform.X = dxDip;
                item.Transform.Y = dyDip;
            }

            if (item.Style == AnnotationStyle.Spotlight)
            {
                spotlightChanged = true;
            }
        }

        if (spotlightChanged)
        {
            RebuildSpotlightDimLayer();
        }
    }

    private void OnAnchoredWindowClosed(IntPtr hwnd)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnAnchoredWindowClosed(hwnd));
            return;
        }

        bool removedAny = false;
        bool spotlightChanged = false;

        for (int i = _pinnedItems.Count - 1; i >= 0; i--)
        {
            if (_pinnedItems[i].AnchorHwnd == hwnd)
            {
                PersistentAnnotationCanvas.Children.Remove(_pinnedItems[i].Visual);
                if (_pinnedItems[i].Style == AnnotationStyle.Spotlight)
                {
                    spotlightChanged = true;
                }
                _pinnedItems.RemoveAt(i);
                removedAny = true;
            }
        }

        if (spotlightChanged)
        {
            RebuildSpotlightDimLayer();
        }

        if (removedAny)
        {
            NotifyPinCountChanged();
        }
    }

    private void RebuildSpotlightDimLayer()
    {
        var activeSpotlights = _pinnedItems
            .Where(i => i.Style == AnnotationStyle.Spotlight && !i.IsHiddenByAnchor && !i.SpotlightDipRect.IsEmpty)
            .ToList();

        if (activeSpotlights.Count == 0)
        {
            SpotlightDimPath.Data = null;
            SpotlightDimPath.Visibility = Visibility.Collapsed;
            return;
        }

        double canvasW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double canvasH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        Geometry dimGeometry = new RectangleGeometry(new Rect(0, 0, canvasW, canvasH));
        foreach (var item in activeSpotlights)
        {
            var shifted = new Rect(
                item.SpotlightDipRect.X + item.OffsetDipX,
                item.SpotlightDipRect.Y + item.OffsetDipY,
                item.SpotlightDipRect.Width,
                item.SpotlightDipRect.Height);
            dimGeometry = new CombinedGeometry(
                GeometryCombineMode.Exclude,
                dimGeometry,
                new RectangleGeometry(shifted, 8, 8));
        }

        dimGeometry.Freeze();
        SpotlightDimPath.Data = dimGeometry;
        SpotlightDimPath.Visibility = Visibility.Visible;
    }

    private void NotifyPinCountChanged()
    {
        PersistentAnnotationCountChanged?.Invoke(_pinnedItems.Count);
    }

    private Canvas BuildTargetVisual(AnnotationSpec spec, Color strokeColor, bool animateRipple)
    {
        Point dipCenter = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };

        if (animateRipple)
        {
            const double rippleStart = 20;
            const double rippleEnd = 68;
            var ripple = new Ellipse
            {
                Width = rippleStart,
                Height = rippleStart,
                Stroke = strokeBrush,
                StrokeThickness = 2.4,
                Opacity = 0.95
            };
            Canvas.SetLeft(ripple, dipCenter.X - rippleStart / 2);
            Canvas.SetTop(ripple, dipCenter.Y - rippleStart / 2);
            container.Children.Add(ripple);

            var duration = TimeSpan.FromMilliseconds(Math.Max(300, spec.DurationMs));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ripple.BeginAnimation(WidthProperty, new DoubleAnimation(rippleStart, rippleEnd, duration) { EasingFunction = ease });
            ripple.BeginAnimation(HeightProperty, new DoubleAnimation(rippleStart, rippleEnd, duration) { EasingFunction = ease });
            ripple.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(dipCenter.X - rippleStart / 2, dipCenter.X - rippleEnd / 2, duration) { EasingFunction = ease });
            ripple.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(dipCenter.Y - rippleStart / 2, dipCenter.Y - rippleEnd / 2, duration) { EasingFunction = ease });
            ripple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0.0, duration) { EasingFunction = ease });
        }

        const double innerSize = 24;
        var innerRing = new Ellipse
        {
            Width = innerSize,
            Height = innerSize,
            Stroke = strokeBrush,
            StrokeThickness = 2.2,
            Fill = new SolidColorBrush(Color.FromArgb(0x2E, strokeColor.R, strokeColor.G, strokeColor.B)),
            Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.75 }
        };
        Canvas.SetLeft(innerRing, dipCenter.X - innerSize / 2);
        Canvas.SetTop(innerRing, dipCenter.Y - innerSize / 2);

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

        container.Children.Add(innerRing);
        container.Children.Add(centerDot);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, dipCenter.X + 16, dipCenter.Y - 12, dipCenter.Y + 16);
        }

        return container;
    }

    private Canvas BuildBoxVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };
        var box = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(6),
            BorderBrush = strokeBrush,
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(0x1E, strokeColor.R, strokeColor.G, strokeColor.B)),
            Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.55 }
        };
        Canvas.SetLeft(box, topLeft.X);
        Canvas.SetTop(box, topLeft.Y);
        container.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, topLeft.X, topLeft.Y - 4, topLeft.Y + height + 5);
        }

        return container;
    }

    private Canvas BuildHighlightVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        var container = new Canvas { IsHitTestVisible = false };

        var wash = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(0x46, strokeColor.R, strokeColor.G, strokeColor.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, strokeColor.R, strokeColor.G, strokeColor.B)),
            BorderThickness = new Thickness(1.4)
        };
        Canvas.SetLeft(wash, topLeft.X);
        Canvas.SetTop(wash, topLeft.Y);
        container.Children.Add(wash);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, topLeft.X, topLeft.Y - 4, topLeft.Y + height + 5);
        }

        return container;
    }

    private Canvas BuildArrowVisual(AnnotationSpec spec, Color strokeColor)
    {
        Point tip = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        Point tail = spec.FromPhysicalX.HasValue && spec.FromPhysicalY.HasValue
            ? PhysicalToCanvasDip(spec.FromPhysicalX.Value, spec.FromPhysicalY.Value)
            : new Point(Math.Max(24, tip.X - 90), Math.Max(24, tip.Y - 64));

        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };

        var shaft = new Line
        {
            X1 = tail.X,
            Y1 = tail.Y,
            X2 = tip.X,
            Y2 = tip.Y,
            Stroke = strokeBrush,
            StrokeThickness = 3.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.7 }
        };
        container.Children.Add(shaft);

        double angle = Math.Atan2(tip.Y - tail.Y, tip.X - tail.X);
        const double headLen = 13.0;
        const double headSpread = 0.45;
        var p1 = new Point(
            tip.X - headLen * Math.Cos(angle - headSpread),
            tip.Y - headLen * Math.Sin(angle - headSpread));
        var p2 = new Point(
            tip.X - headLen * Math.Cos(angle + headSpread),
            tip.Y - headLen * Math.Sin(angle + headSpread));

        var head = new Polygon
        {
            Points = new PointCollection { tip, p1, p2 },
            Fill = strokeBrush
        };
        container.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, tail.X, tail.Y - 8, tail.Y + 10);
        }

        return container;
    }

    private Canvas BuildCalloutVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        bool hasRegion = spec.PhysicalWidth > 8 && spec.PhysicalHeight > 8;
        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };

        if (hasRegion)
        {
            var regionBox = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(5),
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(1.6),
                Background = new SolidColorBrush(Color.FromArgb(0x20, strokeColor.R, strokeColor.G, strokeColor.B))
            };
            Canvas.SetLeft(regionBox, topLeft.X);
            Canvas.SetTop(regionBox, topLeft.Y);
            container.Children.Add(regionBox);
        }

        var stack = new StackPanel();
        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            stack.Children.Add(new TextBlock
            {
                Text = spec.Label!.Length > 64 ? spec.Label[..61] + "..." : spec.Label,
                Foreground = new SolidColorBrush(strokeColor),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, string.IsNullOrWhiteSpace(spec.Body) ? 0 : 4)
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.Body))
        {
            stack.Children.Add(new TextBlock
            {
                Text = spec.Body!.Length > 340 ? spec.Body[..337] + "..." : spec.Body,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17
            });
        }

        var card = new Border
        {
            MaxWidth = 320,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 12, 9),
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xAA, strokeColor.R, strokeColor.G, strokeColor.B)),
            BorderThickness = new Thickness(1.2),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 16, ShadowDepth = 4, Opacity = 0.5 },
            Child = stack
        };

        card.Measure(new Size(320, 400));
        double cardW = card.DesiredSize.Width;
        double cardH = card.DesiredSize.Height;
        double canvasW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double canvasH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        double anchorRight = hasRegion ? topLeft.X + width + 12 : topLeft.X + 16;
        double cardLeft = anchorRight + cardW + 12 <= canvasW
            ? anchorRight
            : Math.Max(12, topLeft.X - cardW - 12);
        double cardTop = Math.Clamp(topLeft.Y, 12, Math.Max(12, canvasH - cardH - 56));

        Canvas.SetLeft(card, cardLeft);
        Canvas.SetTop(card, cardTop);
        container.Children.Add(card);

        return container;
    }

    private (Canvas Visual, Rect DipRect) BuildSpotlightVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        var dipRect = new Rect(topLeft.X, topLeft.Y, width, height);

        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };
        var frame = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(8),
            BorderBrush = strokeBrush,
            BorderThickness = new Thickness(2.2),
            Background = Brushes.Transparent,
            Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.7 }
        };
        Canvas.SetLeft(frame, topLeft.X);
        Canvas.SetTop(frame, topLeft.Y);
        container.Children.Add(frame);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, topLeft.X, topLeft.Y - 6, topLeft.Y + height + 6);
        }

        return (container, dipRect);
    }

    private (Point TopLeft, double Width, double Height) GetDipRect(AnnotationSpec spec)
    {
        Point topLeft = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        Point bottomRight = PhysicalToCanvasDip(
            spec.PhysicalX + Math.Max(16, spec.PhysicalWidth),
            spec.PhysicalY + Math.Max(16, spec.PhysicalHeight));

        double width = Math.Max(16, bottomRight.X - topLeft.X);
        double height = Math.Max(16, bottomRight.Y - topLeft.Y);
        return (topLeft, width, height);
    }

    private void PlaceBadgeNearPoint(
        Canvas container,
        string label,
        Color strokeColor,
        double preferredLeft,
        double aboveAnchorY,
        double belowAnchorY)
    {
        var badge = CreateLabelBadge(label, strokeColor);
        badge.Measure(new Size(400, 100));
        double badgeW = badge.DesiredSize.Width;
        double badgeH = badge.DesiredSize.Height;

        double maxW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double badgeLeft = Math.Clamp(preferredLeft, 8, Math.Max(8, maxW - badgeW - 8));
        double badgeTop = aboveAnchorY - badgeH;
        if (badgeTop < 8)
        {
            badgeTop = belowAnchorY;
        }

        Canvas.SetLeft(badge, badgeLeft);
        Canvas.SetTop(badge, badgeTop);
        container.Children.Add(badge);
    }

    private static Border CreateLabelBadge(string text, Color accentColor)
    {
        string clean = text.Length > 52 ? text[..49] + "..." : text;
        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(Color.FromArgb(0xEA, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, accentColor.R, accentColor.G, accentColor.B)),
            BorderThickness = new Thickness(1.2),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 2, Opacity = 0.45 },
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
        OverlayAccent.DryRun => Color.FromRgb(0xFB, 0x92, 0x3C),      // Warm orange
        _ => Color.FromRgb(0x38, 0xBD, 0xF8)
    };
}
