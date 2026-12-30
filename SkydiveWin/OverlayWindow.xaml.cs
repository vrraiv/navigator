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
        public string? ClientId { get; init; }
        public int? StepNumber { get; init; }
        public required AnnotationStyle Style { get; init; }
        public required UIElement Visual { get; set; }
        public required TranslateTransform Transform { get; init; }
        public required IntPtr AnchorHwnd { get; init; }
        public bool IsSystemOwned { get; init; }
        public PhysicalRect InitialPhysicalBounds { get; init; }
        public int BaselineDeltaPhysicalX { get; init; }
        public int BaselineDeltaPhysicalY { get; init; }
        public IReadOnlyList<Rect> SpotlightDipRects { get; init; } = Array.Empty<Rect>();
        public bool IsHiddenByAnchor { get; set; }
        public double OffsetDipX { get; set; }
        public double OffsetDipY { get; set; }
        public int CurrentDeltaPhysicalX { get; set; }
        public int CurrentDeltaPhysicalY { get; set; }
        public string? FromMarkItemId { get; init; }
        public string? ToMarkItemId { get; init; }
        public AnnotationSpec? ConnectorSpec { get; init; }
        public PhysicalRect LastConnectorFromBounds { get; set; }
        public PhysicalRect LastConnectorToBounds { get; set; }
        public bool HasLinkedConnectorEndpoints => FromMarkItemId is not null || ToMarkItemId is not null;
    }

    private const string AnchorOwnerKey = "overlay";

    private IntPtr _hwnd;
    private AgentRunState _currentState = AgentRunState.Idle;
    private readonly DispatcherTimer _toastTimer;
    private readonly WindowAnchorTracker _anchorTracker;
    private readonly bool _ownsAnchorTracker;
    private readonly List<PinnedAnnotationItem> _pinnedItems = new();
    private readonly HashSet<UIElement> _transientModelVisuals = new();
    private readonly Dictionary<UIElement, DispatcherTimer> _fadingPinnedVisuals = new();
    private readonly object _anchoredModelHwndsSync = new();
    private readonly HashSet<IntPtr> _anchoredModelHwnds = new();
    private readonly ScrollDismissTracker _scrollDismissTracker;
    private UIElement? _selectedRegionVisual;
    private bool _isApprovalCardActive;
    private volatile int _modelPinnedAnnotationCount;
    private volatile int _highestPinnedStepNumber;
    private DipRect? _activeApprovalCanvasDipRect;
    private PhysicalRect? _activeApprovalPhysicalRect;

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
        _anchorTracker.WindowScrollValueChanged += OnAnchoredWindowScrollValueChanged;
        _anchorTracker.ForegroundWindowChanged += OnForegroundWindowChanged;

        _scrollDismissTracker = new ScrollDismissTracker(
            isTrackedWindow: IsAnchoredModelWindow,
            onWindowScrolled: hwnd => FadePinnedAnnotationsForWindow(hwnd));

        Loaded += OnLoaded;
        Closed += OnClosed;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public IntPtr Handle => _hwnd;
    public int PersistentAnnotationCount => _pinnedItems.Count;
    public int ModelPinnedAnnotationCount => _modelPinnedAnnotationCount;
    public int VisibleModelPinnedAnnotationCount => _pinnedItems.Count(i => !i.IsSystemOwned && i.Visual.Visibility == Visibility.Visible);
    public int HighestPinnedStepNumber => _highestPinnedStepNumber;
    public int ActiveSpotlightCutoutCount { get; private set; }
    public PhysicalRect? ActiveApprovalPhysicalRect => _activeApprovalPhysicalRect;
    public bool IsApprovalCardActive => _isApprovalCardActive;
    public bool HasActiveApprovalClip => _activeApprovalCanvasDipRect is { IsEmpty: false };
    internal bool IsScrollHookInstalled => _scrollDismissTracker.IsHookInstalled;
    internal uint ScrollHookThreadId => _scrollDismissTracker.HookThreadId;
    internal bool IsTouchpadRawInputRegistered => _scrollDismissTracker.IsTouchpadRawInputRegistered;
    internal int FadingPinnedVisualCount => _fadingPinnedVisuals.Count;

    public IReadOnlyDictionary<string, PhysicalRect> GetPinnedMarkBoundsByClientId()
    {
        Dictionary<string, PhysicalRect> Snapshot()
        {
            var result = new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);
            foreach (PinnedAnnotationItem item in _pinnedItems)
            {
                if (item.IsSystemOwned || item.IsHiddenByAnchor || string.IsNullOrWhiteSpace(item.ClientId))
                {
                    continue;
                }

                PhysicalRect b = item.InitialPhysicalBounds;
                if (!b.IsEmpty)
                {
                    result[item.ClientId!] = new PhysicalRect(
                        b.Left + item.CurrentDeltaPhysicalX,
                        b.Top + item.CurrentDeltaPhysicalY,
                        b.Width,
                        b.Height);
                }
            }

            return result;
        }

        if (Dispatcher.CheckAccess())
        {
            return Snapshot();
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);
        }

        return Dispatcher.Invoke(Snapshot);
    }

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
            UpdateApprovalClipGeometry();
            RebuildSpotlightDimLayer();
        });
    }

    /// <summary>
    /// Structural safety rule: while a real approval card is showing, hide all model-drawn marks
    /// (persistent, transient, and spotlight dimming) so no model text can sit next to or imitate the card.
    /// </summary>
    public void SetApprovalCardActive(bool active)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => SetApprovalCardActive(active));
            return;
        }

        _isApprovalCardActive = active;
        if (!active)
        {
            _activeApprovalCanvasDipRect = null;
            _activeApprovalPhysicalRect = null;
        }

        ApplyApprovalVisibilityToModelAnnotations();
        UpdateApprovalClipGeometry();
        RebuildSpotlightDimLayer();
    }

    /// <summary>
    /// Excludes an active ApprovalWindow's rectangle from both annotation canvases and hides model-drawn marks
    /// so no transient or pinned mark can ever cover, darken, or sit beside an approval card.
    /// </summary>
    public void SetActiveApprovalRect(Rect? approvalScreenDipRect, PhysicalRect? approvalPhysicalRect)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => SetActiveApprovalRect(approvalScreenDipRect, approvalPhysicalRect));
            return;
        }

        _activeApprovalPhysicalRect = approvalPhysicalRect;
        if (approvalScreenDipRect is { IsEmpty: false } sr && sr.Width > 0 && sr.Height > 0)
        {
            // ApprovalWindow coordinates are in screen DIPs; map into OverlayWindow canvas DIPs.
            double localX = sr.Left - Left;
            double localY = sr.Top - Top;
            if (approvalPhysicalRect is { IsEmpty: false } pr)
            {
                Point tl = PhysicalToCanvasDip(pr.Left, pr.Top);
                Point br = PhysicalToCanvasDip(pr.Right, pr.Bottom);
                _activeApprovalCanvasDipRect = new DipRect(
                    tl.X,
                    tl.Y,
                    Math.Max(1.0, br.X - tl.X),
                    Math.Max(1.0, br.Y - tl.Y));
            }
            else
            {
                _activeApprovalCanvasDipRect = new DipRect(localX, localY, sr.Width, sr.Height);
            }

            _isApprovalCardActive = true;
        }
        else
        {
            _activeApprovalCanvasDipRect = null;
            if (approvalPhysicalRect is null || approvalPhysicalRect.Value.IsEmpty)
            {
                _isApprovalCardActive = false;
            }
        }

        ApplyApprovalVisibilityToModelAnnotations();
        UpdateApprovalClipGeometry();
        RebuildSpotlightDimLayer();
    }

    private void ApplyApprovalVisibilityToModelAnnotations()
    {
        foreach (PinnedAnnotationItem item in _pinnedItems)
        {
            if (item.HasLinkedConnectorEndpoints)
            {
                continue;
            }

            bool visible = !item.IsHiddenByAnchor && (!_isApprovalCardActive || item.IsSystemOwned);
            item.Visual.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        RefreshLinkedConnectors();

        Visibility transientVisibility = _isApprovalCardActive ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement visual in _transientModelVisuals)
        {
            visual.Visibility = transientVisibility;
        }

        foreach (UIElement visual in _fadingPinnedVisuals.Keys)
        {
            visual.Visibility = transientVisibility;
        }
    }

    private void UpdateApprovalClipGeometry()
    {
        if (_activeApprovalCanvasDipRect is not { IsEmpty: false } active)
        {
            AnnotationCanvas.Clip = null;
            PersistentAnnotationCanvas.Clip = null;
            return;
        }

        DipRect canvas = GetCanvasDipBounds();
        DipRect inflated = active.Inflate(6.0);
        var full = new RectangleGeometry(new Rect(0, 0, canvas.Width, canvas.Height));
        var hole = new RectangleGeometry(new Rect(inflated.X, inflated.Y, inflated.Width, inflated.Height), 12, 12);
        var clip = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        clip.Freeze();

        AnnotationCanvas.Clip = clip;
        PersistentAnnotationCanvas.Clip = clip;
    }

    private DipRect GetCanvasDipBounds()
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        return new DipRect(0, 0, Math.Max(1.0, w), Math.Max(1.0, h));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        ClearFadingPinnedVisuals();
        _scrollDismissTracker.Dispose();
        _anchorTracker.WindowPositionChanged -= OnAnchoredWindowPositionChanged;
        _anchorTracker.WindowClosed -= OnAnchoredWindowClosed;
        _anchorTracker.WindowScrollValueChanged -= OnAnchoredWindowScrollValueChanged;
        _anchorTracker.ForegroundWindowChanged -= OnForegroundWindowChanged;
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
            AgentRunState.NeedsApproval => "Needs your OK",
            AgentRunState.NeedsUserAction => "Waiting for you",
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
            AgentRunState.NeedsApproval => Color.FromRgb(0xFA, 0xCC, 0x15),  // Yellow
            AgentRunState.NeedsUserAction => Color.FromRgb(0xF5, 0x9E, 0x0B), // Amber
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
        _transientModelVisuals.Clear();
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

        ClearFadingPinnedVisuals();
        _pinnedItems.Clear();
        _anchorTracker.UntrackOwner(AnchorOwnerKey);
        RebuildSpotlightDimLayer();
        NotifyPinCountChanged();
    }

    private void ClearFadingPinnedVisuals()
    {
        if (_fadingPinnedVisuals.Count == 0)
        {
            return;
        }

        foreach (var (visual, timer) in _fadingPinnedVisuals)
        {
            timer.Stop();
            visual.BeginAnimation(OpacityProperty, null);
            PersistentAnnotationCanvas.Children.Remove(visual);
        }

        _fadingPinnedVisuals.Clear();
    }

    public void NotifyForegroundScrollKey(IntPtr foregroundRootHwnd, int virtualKey, bool altDown)
    {
        _scrollDismissTracker.NotifyScrollKey(foregroundRootHwnd, virtualKey, altDown);
    }

    private void OnAnchoredWindowScrollValueChanged(IntPtr rootHwnd, int idObject)
    {
        _scrollDismissTracker.NotifyNativeScrollEvent(rootHwnd, idObject);
    }

    private void OnForegroundWindowChanged(IntPtr newForegroundRootHwnd)
    {
        if (newForegroundRootHwnd == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(newForegroundRootHwnd, out uint pid);
        bool isSelf = pid != 0 && pid == (uint)Environment.ProcessId;
        IntPtr rootOwner = NativeMethods.GetRootOwnerWindow(newForegroundRootHwnd);
        string className = NativeMethods.GetWindowClassName(newForegroundRootHwnd);

        HandleForegroundWindowChanged(newForegroundRootHwnd, rootOwner, isSelf, className);
    }

    internal void HandleForegroundWindowChanged(
        IntPtr newForegroundRootHwnd,
        IntPtr newForegroundRootOwnerHwnd,
        bool isNewForegroundSelfProcess,
        string? newForegroundWindowClass)
    {
        List<IntPtr>? toFade = null;
        lock (_anchoredModelHwndsSync)
        {
            foreach (IntPtr anchoredHwnd in _anchoredModelHwnds)
            {
                if (ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
                        anchoredHwnd,
                        newForegroundRootHwnd,
                        newForegroundRootOwnerHwnd,
                        isNewForegroundSelfProcess,
                        newForegroundWindowClass))
                {
                    toFade ??= new List<IntPtr>();
                    toFade.Add(anchoredHwnd);
                }
            }
        }

        if (toFade is null)
        {
            return;
        }

        foreach (IntPtr hwnd in toFade)
        {
            FadePinnedAnnotationsForWindow(hwnd);
        }
    }

    private bool IsAnchoredModelWindow(IntPtr rootHwnd)
    {
        if (rootHwnd == IntPtr.Zero)
        {
            return false;
        }

        lock (_anchoredModelHwndsSync)
        {
            return _anchoredModelHwnds.Contains(rootHwnd);
        }
    }

    /// <summary>
    /// Smoothly fades out and removes pinned model-drawn annotations anchored to <paramref name="hwnd"/>
    /// (plus any mark-linked connectors attached to those marks) when the window scrolls, while leaving
    /// Navigator's own system-owned handoff highlights and marks on other windows untouched.
    /// </summary>
    public void FadePinnedAnnotationsForWindow(IntPtr hwnd, int fadeDurationMs = 280)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Dispatcher.InvokeAsync(() => FadePinnedAnnotationsForWindow(hwnd, fadeDurationMs));
            }
            return;
        }

        var fadingItemIds = new HashSet<string>(StringComparer.Ordinal);
        var toFade = new List<PinnedAnnotationItem>();

        foreach (PinnedAnnotationItem item in _pinnedItems)
        {
            if (!item.IsSystemOwned && item.AnchorHwnd == hwnd)
            {
                fadingItemIds.Add(item.Id);
                toFade.Add(item);
            }
        }

        if (toFade.Count == 0)
        {
            return;
        }

        // Also fade any pinned mark-linked connectors attached to one of the fading marks so they never snap or dangle.
        foreach (PinnedAnnotationItem item in _pinnedItems)
        {
            if (item.IsSystemOwned || fadingItemIds.Contains(item.Id) || !item.HasLinkedConnectorEndpoints)
            {
                continue;
            }

            if ((item.FromMarkItemId is not null && fadingItemIds.Contains(item.FromMarkItemId))
                || (item.ToMarkItemId is not null && fadingItemIds.Contains(item.ToMarkItemId)))
            {
                fadingItemIds.Add(item.Id);
                toFade.Add(item);
            }
        }

        bool anySpotlightRemoved = false;
        for (int i = _pinnedItems.Count - 1; i >= 0; i--)
        {
            if (fadingItemIds.Contains(_pinnedItems[i].Id))
            {
                if (_pinnedItems[i].Style == AnnotationStyle.Spotlight)
                {
                    anySpotlightRemoved = true;
                }

                _pinnedItems.RemoveAt(i);
            }
        }

        bool stillAnchoredToHwnd = _pinnedItems.Any(i => i.AnchorHwnd == hwnd);
        if (!stillAnchoredToHwnd)
        {
            _anchorTracker.UntrackWindow(hwnd, AnchorOwnerKey);
        }

        if (_pinnedItems.Count == 0)
        {
            _anchorTracker.UntrackOwner(AnchorOwnerKey);
        }

        if (anySpotlightRemoved)
        {
            RebuildSpotlightDimLayer();
        }

        NotifyPinCountChanged();

        int clampedFadeMs = Math.Clamp(fadeDurationMs, 80, 800);
        foreach (PinnedAnnotationItem item in toFade)
        {
            UIElement visual = item.Visual;
            if (_isApprovalCardActive || visual.Visibility != Visibility.Visible)
            {
                PersistentAnnotationCanvas.Children.Remove(visual);
                continue;
            }

            var cleanupTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(clampedFadeMs + 120)
            };
            _fadingPinnedVisuals[visual] = cleanupTimer;

            void CompleteFade()
            {
                if (_fadingPinnedVisuals.Remove(visual, out DispatcherTimer? activeTimer))
                {
                    activeTimer.Stop();
                    visual.BeginAnimation(OpacityProperty, null);
                    PersistentAnnotationCanvas.Children.Remove(visual);
                }
            }

            var fadeAnim = new DoubleAnimation
            {
                From = visual.Opacity,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(clampedFadeMs),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            fadeAnim.Completed += (_, _) => CompleteFade();
            visual.BeginAnimation(OpacityProperty, fadeAnim);

            // Guarantee cleanup even if DWM throttles/pauses WPF animation frames (e.g., screen lock or RDP disconnect).
            cleanupTimer.Tick += (_, _) => CompleteFade();
            cleanupTimer.Start();
        }
    }

    internal bool SimulateScrollWheelForVerification(IntPtr hwnd, int wheelDelta) =>
        _scrollDismissTracker.NotifyWheelForVerification(hwnd, wheelDelta);

    internal bool SimulateScrollKeyForVerification(IntPtr hwnd, int virtualKey) =>
        _scrollDismissTracker.NotifyScrollKey(hwnd, virtualKey, altDown: false);

    public void RemovePersistentAnnotation(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => RemovePersistentAnnotation(id));
            return;
        }

        int idx = _pinnedItems.FindIndex(item => item.Id.Equals(id, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        PinnedAnnotationItem removed = _pinnedItems[idx];
        PersistentAnnotationCanvas.Children.Remove(removed.Visual);
        _pinnedItems.RemoveAt(idx);

        RefreshLinkedConnectors();

        if (removed.AnchorHwnd != IntPtr.Zero && !_pinnedItems.Any(i => i.AnchorHwnd == removed.AnchorHwnd))
        {
            _anchorTracker.UntrackWindow(removed.AnchorHwnd, AnchorOwnerKey);
        }

        if (_pinnedItems.Count == 0)
        {
            _anchorTracker.UntrackOwner(AnchorOwnerKey);
        }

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

        AddAnnotationVisualOnUiThread(spec, out bool spotlightAdded, out bool pinnedAdded);
        if (spotlightAdded)
        {
            RebuildSpotlightDimLayer();
        }

        if (pinnedAdded)
        {
            NotifyPinCountChanged();
        }
    }

    public void ShowAnnotations(IReadOnlyList<AnnotationSpec> specs, bool clearExisting = false)
    {
        if (specs is null)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowAnnotations(specs, clearExisting));
            return;
        }

        bool anySpotlightChanged = false;
        bool anyPinnedChanged = false;

        if (clearExisting)
        {
            ClearFadingPinnedVisuals();
        }

        if (clearExisting && _pinnedItems.Count > 0)
        {
            for (int i = _pinnedItems.Count - 1; i >= 0; i--)
            {
                PinnedAnnotationItem item = _pinnedItems[i];
                if (item.IsSystemOwned)
                {
                    continue;
                }

                PersistentAnnotationCanvas.Children.Remove(item.Visual);
                if (item.Style == AnnotationStyle.Spotlight)
                {
                    anySpotlightChanged = true;
                }

                _pinnedItems.RemoveAt(i);
                anyPinnedChanged = true;
            }

            if (_pinnedItems.Count == 0)
            {
                _anchorTracker.UntrackOwner(AnchorOwnerKey);
            }
        }

        // Add non-connector marks first so connectors referencing marks later in the same batch
        // bind directly to their live PinnedAnnotationItem endpoints.
        foreach (AnnotationSpec spec in specs)
        {
            if (spec.Style == AnnotationStyle.Connector)
            {
                continue;
            }

            AddAnnotationVisualOnUiThread(spec, out bool spotlightAdded, out bool pinnedAdded);
            anySpotlightChanged |= spotlightAdded;
            anyPinnedChanged |= pinnedAdded;
        }

        foreach (AnnotationSpec spec in specs)
        {
            if (spec.Style != AnnotationStyle.Connector)
            {
                continue;
            }

            AddAnnotationVisualOnUiThread(spec, out bool spotlightAdded, out bool pinnedAdded);
            anySpotlightChanged |= spotlightAdded;
            anyPinnedChanged |= pinnedAdded;
        }

        if (anySpotlightChanged)
        {
            RebuildSpotlightDimLayer();
        }

        if (anyPinnedChanged)
        {
            NotifyPinCountChanged();
        }
    }

    private int CountLiveModelPinnedItems() => _pinnedItems.Count(i => !i.IsSystemOwned);

    private void AddAnnotationVisualOnUiThread(AnnotationSpec spec, out bool spotlightAdded, out bool pinnedAdded)
    {
        spotlightAdded = false;
        pinnedAdded = false;

        if (spec.Persist && !spec.IsSystemOwned && CountLiveModelPinnedItems() >= AnnotationBatchPlanner.MaxPinnedAnnotations)
        {
            return;
        }

        Color strokeColor = GetAccentColor(spec.Accent);
        string? linkedFromItemId = null;
        string? linkedToItemId = null;
        bool startConnectorHidden = false;
        AnnotationSpec effectiveSpec = spec;

        if (spec.Style == AnnotationStyle.Connector && spec.Persist && (spec.FromMarkClientId is not null || spec.ToMarkClientId is not null))
        {
            PinnedAnnotationItem? fromTarget = FindLatestPinnedByClientId(spec.FromMarkClientId);
            PinnedAnnotationItem? toTarget = FindLatestPinnedByClientId(spec.ToMarkClientId);
            linkedFromItemId = fromTarget?.Id;
            linkedToItemId = toTarget?.Id;

            if (fromTarget is not null || toTarget is not null)
            {
                PhysicalRect liveFrom = fromTarget is not null
                    ? GetLivePhysicalBounds(fromTarget)
                    : (spec.ConnectorFromBounds ?? new PhysicalRect((spec.FromPhysicalX ?? spec.PhysicalX) - 2, (spec.FromPhysicalY ?? spec.PhysicalY) - 2, 4, 4));
                PhysicalRect liveTo = toTarget is not null
                    ? GetLivePhysicalBounds(toTarget)
                    : (spec.ConnectorToBounds ?? new PhysicalRect(spec.PhysicalX - 2, spec.PhysicalY - 2, 4, 4));
                effectiveSpec = spec with
                {
                    ConnectorFromBounds = liveFrom,
                    ConnectorToBounds = liveTo,
                    FromPhysicalX = liveFrom.Left + liveFrom.Width / 2,
                    FromPhysicalY = liveFrom.Top + liveFrom.Height / 2,
                    PhysicalX = liveTo.Left + liveTo.Width / 2,
                    PhysicalY = liveTo.Top + liveTo.Height / 2
                };
                startConnectorHidden = (fromTarget?.IsHiddenByAnchor == true) || (toTarget?.IsHiddenByAnchor == true);
            }
        }

        Canvas visual;
        IReadOnlyList<Rect> spotlightDipRects = Array.Empty<Rect>();

        switch (effectiveSpec.Style)
        {
            case AnnotationStyle.Highlight:
                visual = BuildHighlightVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Arrow:
                visual = BuildArrowVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Callout:
                visual = BuildCalloutVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Spotlight:
                (visual, spotlightDipRects) = BuildSpotlightVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.MarginNote:
                visual = BuildMarginNoteVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Underline:
                visual = BuildUnderlineVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Bracket:
                visual = BuildBracketVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Box:
                visual = BuildBoxVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Polyline:
                visual = BuildPolylineVisual(effectiveSpec, strokeColor, smooth: false);
                break;
            case AnnotationStyle.Freehand:
                visual = BuildPolylineVisual(effectiveSpec, strokeColor, smooth: true);
                break;
            case AnnotationStyle.Step:
                visual = BuildStepVisual(effectiveSpec, strokeColor);
                break;
            case AnnotationStyle.Connector:
                visual = BuildConnectorVisual(effectiveSpec, strokeColor);
                break;
            default:
                visual = BuildTargetVisual(effectiveSpec, strokeColor, animateRipple: !effectiveSpec.Persist);
                break;
        }

        // Optional numbered step medallion stamped onto any non-Step mark that carries step=1..99.
        if (effectiveSpec.Style != AnnotationStyle.Step && effectiveSpec.StepNumber is >= 1 and <= AnnotationBatchPlanner.MaxStepNumber)
        {
            AttachCornerStepBadge(visual, effectiveSpec, strokeColor);
        }

        if (effectiveSpec.Persist)
        {
            var transform = new TranslateTransform(0, 0);
            visual.RenderTransform = transform;
            if ((!effectiveSpec.IsSystemOwned && _isApprovalCardActive) || startConnectorHidden)
            {
                visual.Visibility = Visibility.Collapsed;
            }

            bool isMarkLinkedConnector = linkedFromItemId is not null || linkedToItemId is not null;
            IntPtr anchorRoot = IntPtr.Zero;
            int baseDx = 0;
            int baseDy = 0;
            // Mark-linked connectors rebuild directly from their linked endpoints' live positions instead of
            // anchoring as a rigid item to one window (so cross-window drags track each end accurately).
            if (!isMarkLinkedConnector && effectiveSpec.AnchorWindowHandle != IntPtr.Zero)
            {
                IntPtr root = NativeMethods.GetRootWindow(effectiveSpec.AnchorWindowHandle);
                if (root != IntPtr.Zero && _anchorTracker.TrackWindow(root, out baseDx, out baseDy, AnchorOwnerKey))
                {
                    anchorRoot = root;
                }
            }

            PersistentAnnotationCanvas.Children.Add(visual);
            _pinnedItems.Add(new PinnedAnnotationItem
            {
                Id = effectiveSpec.Id,
                ClientId = effectiveSpec.ClientId,
                StepNumber = effectiveSpec.StepNumber,
                Style = effectiveSpec.Style,
                Visual = visual,
                Transform = transform,
                AnchorHwnd = anchorRoot,
                IsSystemOwned = effectiveSpec.IsSystemOwned,
                InitialPhysicalBounds = ComputeInitialPhysicalBounds(effectiveSpec),
                BaselineDeltaPhysicalX = baseDx,
                BaselineDeltaPhysicalY = baseDy,
                SpotlightDipRects = spotlightDipRects,
                FromMarkItemId = linkedFromItemId,
                ToMarkItemId = linkedToItemId,
                ConnectorSpec = isMarkLinkedConnector ? effectiveSpec : null,
                LastConnectorFromBounds = effectiveSpec.ConnectorFromBounds ?? PhysicalRect.Empty,
                LastConnectorToBounds = effectiveSpec.ConnectorToBounds ?? PhysicalRect.Empty
            });

            if (!effectiveSpec.IsSystemOwned && anchorRoot != IntPtr.Zero)
            {
                // Fresh marks pinned on this window should respond immediately to the next scroll.
                _scrollDismissTracker.ForgetWindow(anchorRoot);
            }

            spotlightAdded = effectiveSpec.Style == AnnotationStyle.Spotlight;
            pinnedAdded = true;
        }
        else
        {
            if (!spec.IsSystemOwned)
            {
                _transientModelVisuals.Add(visual);
                if (_isApprovalCardActive)
                {
                    visual.Visibility = Visibility.Collapsed;
                }
            }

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
            AnchorWindowHandle: IntPtr.Zero,
            IsSystemOwned: true));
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
            AnchorWindowHandle: IntPtr.Zero,
            IsSystemOwned: true));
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
            item.Visual.Visibility = (!hidden && (!_isApprovalCardActive || item.IsSystemOwned))
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (!hidden)
            {
                var (itemPxDx, itemPxDy) = WindowAnchorTracker.ComputeItemTranslation(
                    deltaPhysicalX,
                    deltaPhysicalY,
                    item.BaselineDeltaPhysicalX,
                    item.BaselineDeltaPhysicalY);
                double dxDip = itemPxDx / scaleX;
                double dyDip = itemPxDy / scaleY;
                item.CurrentDeltaPhysicalX = itemPxDx;
                item.CurrentDeltaPhysicalY = itemPxDy;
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

        bool connectorsRemoved = RefreshLinkedConnectors();

        if (spotlightChanged)
        {
            RebuildSpotlightDimLayer();
        }

        if (connectorsRemoved)
        {
            NotifyPinCountChanged();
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

        if (RefreshLinkedConnectors())
        {
            removedAny = true;
        }

        if (spotlightChanged)
        {
            RebuildSpotlightDimLayer();
        }

        if (removedAny)
        {
            _scrollDismissTracker.ForgetWindow(hwnd);
            NotifyPinCountChanged();
        }
    }

    private PinnedAnnotationItem? FindLatestPinnedByClientId(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return null;
        }

        for (int i = _pinnedItems.Count - 1; i >= 0; i--)
        {
            PinnedAnnotationItem item = _pinnedItems[i];
            if (!item.IsSystemOwned
                && !string.IsNullOrWhiteSpace(item.ClientId)
                && item.ClientId!.Equals(clientId, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private PinnedAnnotationItem? FindPinnedByItemId(string itemId)
    {
        for (int i = 0; i < _pinnedItems.Count; i++)
        {
            if (_pinnedItems[i].Id.Equals(itemId, StringComparison.Ordinal))
            {
                return _pinnedItems[i];
            }
        }

        return null;
    }

    private static PhysicalRect GetLivePhysicalBounds(PinnedAnnotationItem item)
    {
        PhysicalRect b = item.InitialPhysicalBounds;
        return new PhysicalRect(
            b.Left + item.CurrentDeltaPhysicalX,
            b.Top + item.CurrentDeltaPhysicalY,
            b.Width,
            b.Height);
    }

    /// <summary>
    /// Rebuilds, hides, or removes pinned mark-linked connectors whenever any linked endpoint mark
    /// moves, hides (minimizes), or closes/is removed.
    /// </summary>
    private bool RefreshLinkedConnectors()
    {
        bool anyRemoved = false;

        for (int i = _pinnedItems.Count - 1; i >= 0; i--)
        {
            PinnedAnnotationItem item = _pinnedItems[i];
            if (!item.HasLinkedConnectorEndpoints || item.ConnectorSpec is not { } baseSpec)
            {
                continue;
            }

            LiveConnectorEndpoint? fromEp = null;
            if (item.FromMarkItemId is not null)
            {
                PinnedAnnotationItem? found = FindPinnedByItemId(item.FromMarkItemId);
                fromEp = found is not null
                    ? new LiveConnectorEndpoint(true, found.IsHiddenByAnchor, GetLivePhysicalBounds(found))
                    : new LiveConnectorEndpoint(false, true, PhysicalRect.Empty);
            }

            LiveConnectorEndpoint? toEp = null;
            if (item.ToMarkItemId is not null)
            {
                PinnedAnnotationItem? found = FindPinnedByItemId(item.ToMarkItemId);
                toEp = found is not null
                    ? new LiveConnectorEndpoint(true, found.IsHiddenByAnchor, GetLivePhysicalBounds(found))
                    : new LiveConnectorEndpoint(false, true, PhysicalRect.Empty);
            }

            PhysicalRect staticFrom = baseSpec.ConnectorFromBounds ?? item.LastConnectorFromBounds;
            PhysicalRect staticTo = baseSpec.ConnectorToBounds ?? item.LastConnectorToBounds;
            LiveConnectorState state = AnnotationGeometry.ResolveLiveConnectorState(
                fromEp,
                toEp,
                staticFrom,
                staticTo,
                _isApprovalCardActive);

            if (state.Visibility == LiveConnectorVisibility.Removed)
            {
                PersistentAnnotationCanvas.Children.Remove(item.Visual);
                _pinnedItems.RemoveAt(i);
                anyRemoved = true;
                continue;
            }

            if (state.FromBounds != item.LastConnectorFromBounds || state.ToBounds != item.LastConnectorToBounds)
            {
                AnnotationSpec updatedSpec = baseSpec with
                {
                    ConnectorFromBounds = state.FromBounds,
                    ConnectorToBounds = state.ToBounds,
                    FromPhysicalX = state.FromBounds.Left + state.FromBounds.Width / 2,
                    FromPhysicalY = state.FromBounds.Top + state.FromBounds.Height / 2,
                    PhysicalX = state.ToBounds.Left + state.ToBounds.Width / 2,
                    PhysicalY = state.ToBounds.Top + state.ToBounds.Height / 2
                };

                Color strokeColor = GetAccentColor(updatedSpec.Accent);
                Canvas rebuilt = BuildConnectorVisual(updatedSpec, strokeColor);
                if (updatedSpec.StepNumber is >= 1 and <= AnnotationBatchPlanner.MaxStepNumber)
                {
                    AttachCornerStepBadge(rebuilt, updatedSpec, strokeColor);
                }

                rebuilt.RenderTransform = item.Transform;
                int childIndex = PersistentAnnotationCanvas.Children.IndexOf(item.Visual);
                if (childIndex >= 0)
                {
                    PersistentAnnotationCanvas.Children.RemoveAt(childIndex);
                    PersistentAnnotationCanvas.Children.Insert(childIndex, rebuilt);
                }
                else
                {
                    PersistentAnnotationCanvas.Children.Add(rebuilt);
                }

                item.Visual = rebuilt;
                item.LastConnectorFromBounds = state.FromBounds;
                item.LastConnectorToBounds = state.ToBounds;
            }

            item.Visual.Visibility = state.Visibility == LiveConnectorVisibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        return anyRemoved;
    }

    internal (PhysicalRect From, PhysicalRect To, bool Visible)? GetPinnedConnectorStateForVerification(string id)
    {
        PinnedAnnotationItem? item = FindPinnedByItemId(id);
        if (item is null)
        {
            return null;
        }

        return (item.LastConnectorFromBounds, item.LastConnectorToBounds, item.Visual.Visibility == Visibility.Visible);
    }

    internal void SimulateAnchoredWindowChangeForVerification(IntPtr hwnd, int deltaX, int deltaY, bool hidden) =>
        OnAnchoredWindowPositionChanged(hwnd, deltaX, deltaY, hidden);

    internal void SimulateAnchoredWindowClosedForVerification(IntPtr hwnd) =>
        OnAnchoredWindowClosed(hwnd);

    private void RebuildSpotlightDimLayer()
    {
        if (_isApprovalCardActive)
        {
            ActiveSpotlightCutoutCount = 0;
            SpotlightDimPath.Data = null;
            SpotlightDimPath.Visibility = Visibility.Collapsed;
            return;
        }

        var spotlightDipRects = new List<DipRect>();
        foreach (PinnedAnnotationItem item in _pinnedItems)
        {
            if (item.Style != AnnotationStyle.Spotlight || item.IsHiddenByAnchor || item.SpotlightDipRects.Count == 0)
            {
                continue;
            }

            foreach (Rect r in item.SpotlightDipRects)
            {
                if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                {
                    spotlightDipRects.Add(new DipRect(
                        r.X + item.OffsetDipX,
                        r.Y + item.OffsetDipY,
                        r.Width,
                        r.Height));
                }
            }
        }

        if (spotlightDipRects.Count == 0)
        {
            ActiveSpotlightCutoutCount = 0;
            SpotlightDimPath.Data = null;
            SpotlightDimPath.Visibility = Visibility.Collapsed;
            return;
        }

        DipRect canvas = GetCanvasDipBounds();
        var targetCutouts = AnnotationGeometry.ComputeSpotlightCutouts(
            spotlightDipRects,
            activeApprovalRect: null,
            canvas);
        var cutouts = AnnotationGeometry.ComputeSpotlightCutouts(
            spotlightDipRects,
            _activeApprovalCanvasDipRect,
            canvas);

        ActiveSpotlightCutoutCount = targetCutouts.Count;

        Geometry dimGeometry = new RectangleGeometry(new Rect(0, 0, canvas.Width, canvas.Height));
        foreach (DipRect cutout in cutouts)
        {
            dimGeometry = new CombinedGeometry(
                GeometryCombineMode.Exclude,
                dimGeometry,
                new RectangleGeometry(new Rect(cutout.X, cutout.Y, cutout.Width, cutout.Height), 8, 8));
        }

        dimGeometry.Freeze();
        SpotlightDimPath.Data = dimGeometry;
        SpotlightDimPath.Visibility = Visibility.Visible;
    }

    private void NotifyPinCountChanged()
    {
        int modelCount = 0;
        int maxStep = 0;
        bool hasAnchoredModelMarks = false;
        lock (_anchoredModelHwndsSync)
        {
            _anchoredModelHwnds.Clear();
            foreach (PinnedAnnotationItem item in _pinnedItems)
            {
                if (!item.IsSystemOwned)
                {
                    modelCount++;
                    if (item.StepNumber is int s && s > maxStep)
                    {
                        maxStep = s;
                    }

                    if (item.AnchorHwnd != IntPtr.Zero)
                    {
                        _anchoredModelHwnds.Add(item.AnchorHwnd);
                        hasAnchoredModelMarks = true;
                    }
                }
            }
        }

        _modelPinnedAnnotationCount = modelCount;
        _highestPinnedStepNumber = maxStep;
        _scrollDismissTracker.SetActive(hasAnchoredModelMarks);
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
            double labelLeft = topLeft.X + (spec.StepNumber.HasValue ? 20.0 : 0.0);
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, labelLeft, topLeft.Y - 4, topLeft.Y + height + 5, spec.IsLightBackground);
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
            double labelLeft = topLeft.X + (spec.StepNumber.HasValue ? 20.0 : 0.0);
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, labelLeft, topLeft.Y - 4, topLeft.Y + height + 5, spec.IsLightBackground);
        }

        return container;
    }

    private Canvas BuildArrowVisual(AnnotationSpec spec, Color strokeColor)
    {
        Point tipPt = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        DipPoint? tailOpt = spec.FromPhysicalX.HasValue && spec.FromPhysicalY.HasValue
            ? new DipPoint(
                PhysicalToCanvasDip(spec.FromPhysicalX.Value, spec.FromPhysicalY.Value).X,
                PhysicalToCanvasDip(spec.FromPhysicalX.Value, spec.FromPhysicalY.Value).Y)
            : null;
        ArrowLayout layout = AnnotationGeometry.ComputeArrowLayout(
            new DipPoint(tipPt.X, tipPt.Y),
            tailOpt,
            GetCanvasDipBounds());

        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };

        var shaft = new Line
        {
            X1 = layout.Tail.X,
            Y1 = layout.Tail.Y,
            X2 = layout.Tip.X,
            Y2 = layout.Tip.Y,
            Stroke = strokeBrush,
            StrokeThickness = 3.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.7 }
        };
        container.Children.Add(shaft);

        var head = new Polygon
        {
            Points = new PointCollection
            {
                new Point(layout.Tip.X, layout.Tip.Y),
                new Point(layout.HeadLeft.X, layout.HeadLeft.Y),
                new Point(layout.HeadRight.X, layout.HeadRight.Y)
            },
            Fill = strokeBrush
        };
        container.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, layout.Tail.X, layout.Tail.Y - 8, layout.Tail.Y + 10, spec.IsLightBackground);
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
        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            stack.Children.Add(new TextBlock
            {
                Text = spec.Label!.Length > 64 ? spec.Label[..61] + "..." : spec.Label,
                Foreground = new SolidColorBrush(inkAccent),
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
                Foreground = new SolidColorBrush(spec.IsLightBackground
                    ? Color.FromRgb(0x1E, 0x29, 0x3B)
                    : Color.FromRgb(0xF1, 0xF5, 0xF9)),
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
            Background = new SolidColorBrush(spec.IsLightBackground
                ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xEE, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(spec.IsLightBackground
                ? Color.FromArgb(0x66, inkAccent.R, inkAccent.G, inkAccent.B)
                : Color.FromArgb(0xAA, strokeColor.R, strokeColor.G, strokeColor.B)),
            BorderThickness = new Thickness(1.1),
            Effect = new DropShadowEffect
            {
                Color = spec.IsLightBackground ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = spec.IsLightBackground ? 0.14 : 0.48
            },
            Child = stack
        };

        card.Measure(new Size(320, 400));
        DipRect cardRect = AnnotationGeometry.ComputeCalloutCardRect(
            new DipRect(topLeft.X, topLeft.Y, width, height),
            hasRegion,
            card.DesiredSize.Width,
            card.DesiredSize.Height,
            GetCanvasDipBounds(),
            _activeApprovalCanvasDipRect);

        Canvas.SetLeft(card, cardRect.Left);
        Canvas.SetTop(card, cardRect.Top);
        container.Children.Add(card);

        return container;
    }

    private Canvas BuildMarginNoteVisual(AnnotationSpec spec, Color strokeColor)
    {
        Point anchor = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        var accentBrush = new SolidColorBrush(inkAccent);
        accentBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };

        var stack = new StackPanel();
        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            stack.Children.Add(new TextBlock
            {
                Text = spec.Label!.Length > 68 ? spec.Label[..65] + "..." : spec.Label,
                Foreground = accentBrush,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, string.IsNullOrWhiteSpace(spec.Body) ? 0 : 3)
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.Body))
        {
            stack.Children.Add(new TextBlock
            {
                Text = spec.Body!.Length > 420 ? spec.Body[..417] + "..." : spec.Body,
                Foreground = new SolidColorBrush(spec.IsLightBackground
                    ? Color.FromRgb(0x1E, 0x29, 0x3B)
                    : Color.FromRgb(0xE2, 0xE8, 0xF0)),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.8,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.5
            });
        }

        double maxNoteW = spec.PhysicalWidth > 80
            ? Math.Clamp(GetDipRect(spec).Width, 180, 340)
            : 290;

        var note = new Border
        {
            MaxWidth = maxNoteW,
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(2.5, 0, 0, 0),
            Background = new SolidColorBrush(spec.IsLightBackground
                ? Color.FromArgb(0xE2, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xDC, 0x0F, 0x17, 0x2A)),
            Child = stack
        };

        note.Measure(new Size(maxNoteW, 420));
        DipRect noteRect = AnnotationGeometry.PlaceFloatingCard(
            anchor.X,
            anchor.Y,
            note.DesiredSize.Width,
            note.DesiredSize.Height,
            GetCanvasDipBounds(),
            _activeApprovalCanvasDipRect);
        double noteW = noteRect.Width;
        double noteH = noteRect.Height;
        double noteLeft = noteRect.Left;
        double noteTop = noteRect.Top;

        // Optional delicate curved leader line from target point (from_x, from_y) in the document to the margin note.
        if (spec.FromPhysicalX.HasValue && spec.FromPhysicalY.HasValue)
        {
            Point targetPt = PhysicalToCanvasDip(spec.FromPhysicalX.Value, spec.FromPhysicalY.Value);
            double attachX = targetPt.X <= noteLeft ? noteLeft : noteLeft + noteW;
            double attachY = noteTop + Math.Min(18, noteH / 2.0);
            double midX = (targetPt.X + attachX) / 2.0;

            var figure = new PathFigure { StartPoint = targetPt };
            figure.Segments.Add(new BezierSegment(
                new Point(midX, targetPt.Y),
                new Point(midX, attachY),
                new Point(attachX, attachY),
                isStroked: true));

            var connector = new Path
            {
                Stroke = new SolidColorBrush(Color.FromArgb(0xB8, inkAccent.R, inkAccent.G, inkAccent.B)),
                StrokeThickness = 1.5,
                StrokeDashCap = PenLineCap.Round,
                Data = new PathGeometry { Figures = { figure } }
            };
            container.Children.Add(connector);

            const double dotSize = 6;
            var dot = new Ellipse
            {
                Width = dotSize,
                Height = dotSize,
                Fill = accentBrush
            };
            Canvas.SetLeft(dot, targetPt.X - dotSize / 2.0);
            Canvas.SetTop(dot, targetPt.Y - dotSize / 2.0);
            container.Children.Add(dot);
        }

        Canvas.SetLeft(note, noteLeft);
        Canvas.SetTop(note, noteTop);
        container.Children.Add(note);
        return container;
    }

    private Canvas BuildUnderlineVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        double lineY = topLeft.Y + height;

        var container = new Canvas { IsHitTestVisible = false };

        var softGlow = new Rectangle
        {
            Width = width,
            Height = 6,
            RadiusX = 3,
            RadiusY = 3,
            Fill = new SolidColorBrush(Color.FromArgb(0x36, strokeColor.R, strokeColor.G, strokeColor.B))
        };
        Canvas.SetLeft(softGlow, topLeft.X);
        Canvas.SetTop(softGlow, lineY - 4);
        container.Children.Add(softGlow);

        var line = new Line
        {
            X1 = topLeft.X,
            Y1 = lineY,
            X2 = topLeft.X + width,
            Y2 = lineY,
            Stroke = new SolidColorBrush(inkAccent),
            StrokeThickness = 2.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        container.Children.Add(line);

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            double labelLeft = topLeft.X + (spec.StepNumber.HasValue ? 20.0 : 0.0);
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, labelLeft, topLeft.Y - 4, lineY + 6, spec.IsLightBackground);
        }

        return container;
    }

    private Canvas BuildBracketVisual(AnnotationSpec spec, Color strokeColor)
    {
        var (topLeft, width, height) = GetDipRect(spec);
        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        var accentBrush = new SolidColorBrush(inkAccent);
        accentBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };
        DipRect canvas = GetCanvasDipBounds();
        BracketLayout layout = AnnotationGeometry.ComputeBracketLayout(
            new DipRect(topLeft.X, topLeft.Y, width, height),
            canvas);

        var figure = new PathFigure { StartPoint = new Point(layout.TickEndX, layout.TopY) };
        figure.Segments.Add(new PolyLineSegment(
            new[]
            {
                new Point(layout.BracketX, layout.TopY),
                new Point(layout.BracketX, layout.BottomY),
                new Point(layout.TickEndX, layout.BottomY)
            },
            isStroked: true));

        var bracket = new Path
        {
            Stroke = accentBrush,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = new PathGeometry { Figures = { figure } }
        };
        container.Children.Add(bracket);

        if (!string.IsNullOrWhiteSpace(spec.Label) || !string.IsNullOrWhiteSpace(spec.Body))
        {
            var stack = new StackPanel();
            if (!string.IsNullOrWhiteSpace(spec.Label))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = spec.Label!.Length > 60 ? spec.Label[..57] + "..." : spec.Label,
                    Foreground = accentBrush,
                    FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            if (!string.IsNullOrWhiteSpace(spec.Body))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = spec.Body!.Length > 260 ? spec.Body[..257] + "..." : spec.Body,
                    Foreground = new SolidColorBrush(spec.IsLightBackground
                        ? Color.FromRgb(0x1E, 0x29, 0x3B)
                        : Color.FromRgb(0xE2, 0xE8, 0xF0)),
                    FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            var caption = new Border
            {
                MaxWidth = 260,
                Padding = new Thickness(8, 5, 8, 5),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(spec.IsLightBackground
                    ? Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xD8, 0x0F, 0x17, 0x2A)),
                Child = stack
            };
            caption.Measure(new Size(260, 260));
            double capW = caption.DesiredSize.Width;
            double capH = caption.DesiredSize.Height;
            double preferredCapLeft = layout.PlaceOnRight
                ? layout.BracketX + 8
                : layout.BracketX - capW - 8;
            double alternateCapLeft = layout.PlaceOnRight
                ? layout.BracketX - capW - 8
                : layout.BracketX + 8;

            DipRect capRect = AnnotationGeometry.PlaceFloatingCard(
                preferredCapLeft,
                (layout.TopY + layout.BottomY - capH) / 2.0,
                capW,
                capH,
                canvas,
                _activeApprovalCanvasDipRect,
                alternateLeft: alternateCapLeft);
            Canvas.SetLeft(caption, capRect.Left);
            Canvas.SetTop(caption, capRect.Top);
            container.Children.Add(caption);
        }

        return container;
    }

    private (Canvas Visual, IReadOnlyList<Rect> DipRects) BuildSpotlightVisual(AnnotationSpec spec, Color strokeColor)
    {
        var dipRects = new List<Rect>();
        if (spec.SpotlightCutouts is { Count: > 0 } cutouts)
        {
            foreach (PhysicalRect pr in cutouts)
            {
                if (pr.IsEmpty) continue;
                Point tl = PhysicalToCanvasDip(pr.Left, pr.Top);
                Point br = PhysicalToCanvasDip(pr.Right, pr.Bottom);
                dipRects.Add(new Rect(tl.X, tl.Y, Math.Max(16, br.X - tl.X), Math.Max(16, br.Y - tl.Y)));
            }
        }

        if (dipRects.Count == 0)
        {
            var (topLeft, width, height) = GetDipRect(spec);
            dipRects.Add(new Rect(topLeft.X, topLeft.Y, width, height));
        }

        var strokeBrush = new SolidColorBrush(strokeColor);
        strokeBrush.Freeze();

        var container = new Canvas { IsHitTestVisible = false };
        foreach (Rect r in dipRects)
        {
            var frame = new Border
            {
                Width = r.Width,
                Height = r.Height,
                CornerRadius = new CornerRadius(8),
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(2.2),
                Background = Brushes.Transparent,
                Effect = new DropShadowEffect { Color = strokeColor, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.7 }
            };
            Canvas.SetLeft(frame, r.X);
            Canvas.SetTop(frame, r.Y);
            container.Children.Add(frame);
        }

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            Rect primary = dipRects[0];
            double labelLeft = primary.X + (spec.StepNumber.HasValue ? 20.0 : 0.0);
            PlaceBadgeNearPoint(container, spec.Label!, strokeColor, labelLeft, primary.Y - 6, primary.Y + primary.Height + 6);
        }

        return (container, dipRects);
    }

    private Canvas BuildPolylineVisual(AnnotationSpec spec, Color strokeColor, bool smooth)
    {
        var container = new Canvas { IsHitTestVisible = false };
        if (spec.PhysicalPoints is not { Count: >= 2 } rawPts)
        {
            return container;
        }

        var dipPoints = new List<DipPoint>(rawPts.Count);
        foreach (PhysicalPoint pp in rawPts)
        {
            Point dp = PhysicalToCanvasDip(pp.X, pp.Y);
            dipPoints.Add(new DipPoint(dp.X, dp.Y));
        }

        PolylineLayout layout = AnnotationGeometry.ComputePolylineLayout(
            dipPoints,
            GetCanvasDipBounds(),
            spec.Closed,
            smooth,
            spec.ArrowEnd);
        if (!layout.IsValid)
        {
            return container;
        }

        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        var strokeBrush = new SolidColorBrush(inkAccent);
        strokeBrush.Freeze();

        var figure = new PathFigure
        {
            StartPoint = new Point(layout.Vertices[0].X, layout.Vertices[0].Y),
            IsClosed = layout.Closed,
            IsFilled = layout.Closed
        };

        if (smooth && layout.SmoothSegments.Count > 0)
        {
            foreach (CubicBezierSegmentData seg in layout.SmoothSegments)
            {
                figure.Segments.Add(new BezierSegment(
                    new Point(seg.Control1.X, seg.Control1.Y),
                    new Point(seg.Control2.X, seg.Control2.Y),
                    new Point(seg.EndPoint.X, seg.EndPoint.Y),
                    isStroked: true));
            }
        }
        else
        {
            var polyPts = new PointCollection(layout.Vertices.Count - 1);
            for (int i = 1; i < layout.Vertices.Count; i++)
            {
                polyPts.Add(new Point(layout.Vertices[i].X, layout.Vertices[i].Y));
            }

            figure.Segments.Add(new PolyLineSegment(polyPts, isStroked: true));
        }

        var geometry = new PathGeometry { Figures = { figure } };
        geometry.Freeze();

        // Soft glow underlay so hand-drawn strokes read clearly over both light pages and dark UIs.
        var glowPath = new Path
        {
            Data = geometry,
            Stroke = new SolidColorBrush(Color.FromArgb(0x40, strokeColor.R, strokeColor.G, strokeColor.B)),
            StrokeThickness = 7.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = layout.Closed
                ? new SolidColorBrush(Color.FromArgb(0x22, strokeColor.R, strokeColor.G, strokeColor.B))
                : null
        };
        container.Children.Add(glowPath);

        var mainPath = new Path
        {
            Data = geometry,
            Stroke = strokeBrush,
            StrokeThickness = smooth ? 3.2 : 2.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        if (spec.Dashed)
        {
            mainPath.StrokeDashArray = new DoubleCollection { 5, 4 };
        }
        container.Children.Add(mainPath);

        if (layout.EndArrowHead is { } head)
        {
            container.Children.Add(new Polygon
            {
                Points = new PointCollection
                {
                    new Point(head.Tip.X, head.Tip.Y),
                    new Point(head.HeadLeft.X, head.HeadLeft.Y),
                    new Point(head.HeadRight.X, head.HeadRight.Y)
                },
                Fill = strokeBrush
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            double labelLeft = layout.LabelAnchor.X + (spec.StepNumber.HasValue ? 20.0 : 0.0);
            PlaceBadgeNearPoint(
                container,
                spec.Label!,
                strokeColor,
                labelLeft,
                layout.LabelAnchor.Y - 8,
                layout.LabelAnchor.Y + 12,
                spec.IsLightBackground);
        }

        return container;
    }

    private Canvas BuildStepVisual(AnnotationSpec spec, Color strokeColor)
    {
        var container = new Canvas { IsHitTestVisible = false };
        Point dipPt = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
        int stepNum = Math.Clamp(spec.StepNumber ?? 1, 1, AnnotationBatchPlanner.MaxStepNumber);

        StepBadgeLayout layout = AnnotationGeometry.ComputeStepBadgeLayout(
            new DipPoint(dipPt.X, dipPt.Y),
            hostRegion: null,
            GetCanvasDipBounds(),
            _activeApprovalCanvasDipRect,
            diameter: 28.0);

        Border medallion = CreateStepMedallion(stepNum, strokeColor, layout.BadgeRect.Width, spec.IsLightBackground);
        Canvas.SetLeft(medallion, layout.BadgeRect.Left);
        Canvas.SetTop(medallion, layout.BadgeRect.Top);
        container.Children.Add(medallion);

        if (!string.IsNullOrWhiteSpace(spec.Body))
        {
            var stack = new StackPanel();
            Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
            if (!string.IsNullOrWhiteSpace(spec.Label))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = spec.Label!.Length > 60 ? spec.Label[..57] + "..." : spec.Label,
                    Foreground = new SolidColorBrush(inkAccent),
                    FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 3)
                });
            }

            stack.Children.Add(new TextBlock
            {
                Text = spec.Body!.Length > 260 ? spec.Body[..257] + "..." : spec.Body,
                Foreground = new SolidColorBrush(spec.IsLightBackground
                    ? Color.FromRgb(0x1E, 0x29, 0x3B)
                    : Color.FromRgb(0xF1, 0xF5, 0xF9)),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.8,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.5
            });

            var card = new Border
            {
                MaxWidth = 280,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                Background = new SolidColorBrush(spec.IsLightBackground
                    ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xEE, 0x0F, 0x17, 0x2A)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, inkAccent.R, inkAccent.G, inkAccent.B)),
                BorderThickness = new Thickness(1.1),
                Child = stack
            };
            card.Measure(new Size(280, 260));
            DipRect cardRect = AnnotationGeometry.ComputeCalloutCardRect(
                layout.BadgeRect,
                hasRegion: true,
                card.DesiredSize.Width,
                card.DesiredSize.Height,
                GetCanvasDipBounds(),
                _activeApprovalCanvasDipRect);
            Canvas.SetLeft(card, cardRect.Left);
            Canvas.SetTop(card, cardRect.Top);
            container.Children.Add(card);
        }
        else if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            var badge = CreateLabelBadge(spec.Label!, strokeColor, spec.IsLightBackground);
            badge.Measure(new Size(320, 100));
            double badgeW = badge.DesiredSize.Width;
            double badgeH = badge.DesiredSize.Height;
            DipRect canvas = GetCanvasDipBounds();
            double rightLeft = layout.BadgeRect.Right + 8.0;
            double leftLeft = layout.BadgeRect.Left - badgeW - 8.0;
            bool fitsRight = rightLeft + badgeW + 8.0 <= canvas.Right;
            DipRect badgeRect = AnnotationGeometry.PlaceFloatingCard(
                fitsRight ? rightLeft : leftLeft,
                layout.Center.Y - badgeH / 2.0,
                badgeW,
                badgeH,
                canvas,
                _activeApprovalCanvasDipRect,
                bottomReserveDip: 12.0,
                alternateLeft: fitsRight ? leftLeft : rightLeft);
            Canvas.SetLeft(badge, badgeRect.Left);
            Canvas.SetTop(badge, badgeRect.Top);
            container.Children.Add(badge);
        }

        return container;
    }

    private Canvas BuildConnectorVisual(AnnotationSpec spec, Color strokeColor)
    {
        var container = new Canvas { IsHitTestVisible = false };

        DipRect fromDip;
        if (spec.ConnectorFromBounds is { IsEmpty: false } fb)
        {
            Point tl = PhysicalToCanvasDip(fb.Left, fb.Top);
            Point br = PhysicalToCanvasDip(fb.Right, fb.Bottom);
            fromDip = new DipRect(tl.X, tl.Y, Math.Max(1.0, br.X - tl.X), Math.Max(1.0, br.Y - tl.Y));
        }
        else if (spec.FromPhysicalX.HasValue && spec.FromPhysicalY.HasValue)
        {
            Point pt = PhysicalToCanvasDip(spec.FromPhysicalX.Value, spec.FromPhysicalY.Value);
            fromDip = new DipRect(pt.X - 2, pt.Y - 2, 4, 4);
        }
        else
        {
            return container;
        }

        DipRect toDip;
        if (spec.ConnectorToBounds is { IsEmpty: false } tb)
        {
            Point tl = PhysicalToCanvasDip(tb.Left, tb.Top);
            Point br = PhysicalToCanvasDip(tb.Right, tb.Bottom);
            toDip = new DipRect(tl.X, tl.Y, Math.Max(1.0, br.X - tl.X), Math.Max(1.0, br.Y - tl.Y));
        }
        else
        {
            Point pt = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
            toDip = new DipRect(pt.X - 2, pt.Y - 2, 4, 4);
        }

        DipRect canvas = GetCanvasDipBounds();
        ConnectorLayout layout = AnnotationGeometry.ComputeConnectorLayout(
            fromDip,
            toDip,
            canvas,
            spec.Curved,
            spec.ArrowEnd);
        if (!layout.IsValid)
        {
            return container;
        }

        Color inkAccent = GetInkAccentColor(strokeColor, spec.IsLightBackground);
        var strokeBrush = new SolidColorBrush(inkAccent);
        strokeBrush.Freeze();

        var figure = new PathFigure { StartPoint = new Point(layout.Start.X, layout.Start.Y) };
        if (layout.Curved)
        {
            figure.Segments.Add(new QuadraticBezierSegment(
                new Point(layout.Control.X, layout.Control.Y),
                new Point(layout.End.X, layout.End.Y),
                isStroked: true));
        }
        else
        {
            figure.Segments.Add(new LineSegment(new Point(layout.End.X, layout.End.Y), isStroked: true));
        }

        var geometry = new PathGeometry { Figures = { figure } };
        geometry.Freeze();

        var glowPath = new Path
        {
            Data = geometry,
            Stroke = new SolidColorBrush(Color.FromArgb(0x36, strokeColor.R, strokeColor.G, strokeColor.B)),
            StrokeThickness = 6.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        container.Children.Add(glowPath);

        var linePath = new Path
        {
            Data = geometry,
            Stroke = strokeBrush,
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        if (spec.Dashed)
        {
            linePath.StrokeDashArray = new DoubleCollection { 5, 4 };
        }
        container.Children.Add(linePath);

        // Anchor dot at connector start so origin is clear.
        const double startDotSize = 7.0;
        var startDot = new Ellipse
        {
            Width = startDotSize,
            Height = startDotSize,
            Fill = strokeBrush
        };
        Canvas.SetLeft(startDot, layout.Start.X - startDotSize / 2.0);
        Canvas.SetTop(startDot, layout.Start.Y - startDotSize / 2.0);
        container.Children.Add(startDot);

        if (layout.EndArrowHead is { } head)
        {
            container.Children.Add(new Polygon
            {
                Points = new PointCollection
                {
                    new Point(head.Tip.X, head.Tip.Y),
                    new Point(head.HeadLeft.X, head.HeadLeft.Y),
                    new Point(head.HeadRight.X, head.HeadRight.Y)
                },
                Fill = strokeBrush
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.Label))
        {
            var pill = CreateLabelBadge(spec.Label!, strokeColor, spec.IsLightBackground);
            pill.Measure(new Size(260, 80));
            DipRect pillRect = AnnotationGeometry.PlaceFloatingCard(
                layout.Midpoint.X - pill.DesiredSize.Width / 2.0,
                layout.Midpoint.Y - pill.DesiredSize.Height / 2.0,
                pill.DesiredSize.Width,
                pill.DesiredSize.Height,
                canvas,
                _activeApprovalCanvasDipRect,
                bottomReserveDip: 12.0);
            Canvas.SetLeft(pill, pillRect.Left);
            Canvas.SetTop(pill, pillRect.Top);
            container.Children.Add(pill);
        }

        return container;
    }

    private void AttachCornerStepBadge(Canvas container, AnnotationSpec spec, Color strokeColor)
    {
        if (spec.StepNumber is not (>= 1 and <= AnnotationBatchPlanner.MaxStepNumber))
        {
            return;
        }

        DipPoint anchor;
        DipRect? hostRegion = null;
        if (spec.Style == AnnotationStyle.Spotlight && spec.SpotlightCutouts is { Count: > 0 } cutouts)
        {
            Point tl = PhysicalToCanvasDip(cutouts[0].Left, cutouts[0].Top);
            Point br = PhysicalToCanvasDip(cutouts[0].Right, cutouts[0].Bottom);
            hostRegion = new DipRect(tl.X, tl.Y, Math.Max(16, br.X - tl.X), Math.Max(16, br.Y - tl.Y));
            anchor = new DipPoint(tl.X, tl.Y);
        }
        else if (spec.PhysicalWidth > 8 && spec.PhysicalHeight > 8)
        {
            var (tl, w, h) = GetDipRect(spec);
            hostRegion = new DipRect(tl.X, tl.Y, w, h);
            anchor = new DipPoint(tl.X, tl.Y);
        }
        else
        {
            Point pt = PhysicalToCanvasDip(spec.PhysicalX, spec.PhysicalY);
            anchor = new DipPoint(pt.X - 18, pt.Y - 18);
        }

        StepBadgeLayout stepLayout = AnnotationGeometry.ComputeStepBadgeLayout(
            anchor,
            hostRegion,
            GetCanvasDipBounds(),
            _activeApprovalCanvasDipRect,
            diameter: 24.0);

        Border medallion = CreateStepMedallion(spec.StepNumber.Value, strokeColor, stepLayout.BadgeRect.Width, spec.IsLightBackground);
        Canvas.SetLeft(medallion, stepLayout.BadgeRect.Left);
        Canvas.SetTop(medallion, stepLayout.BadgeRect.Top);
        container.Children.Add(medallion);
    }

    private static Border CreateStepMedallion(int stepNumber, Color accentColor, double diameter, bool isLightBackground)
    {
        Color fillColor = GetInkAccentColor(accentColor, isLightBackground);
        return new Border
        {
            Width = diameter,
            Height = diameter,
            CornerRadius = new CornerRadius(diameter / 2.0),
            Background = new SolidColorBrush(fillColor),
            BorderBrush = new SolidColorBrush(isLightBackground
                ? Colors.White
                : Color.FromRgb(0x0F, 0x17, 0x2A)),
            BorderThickness = new Thickness(2.0),
            Effect = new DropShadowEffect
            {
                Color = isLightBackground ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black,
                BlurRadius = 8,
                ShadowDepth = 2,
                Opacity = isLightBackground ? 0.25 : 0.55
            },
            Child = new TextBlock
            {
                Text = stepNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = stepNumber >= 10 ? 11.0 : 12.5,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static PhysicalRect ComputeInitialPhysicalBounds(AnnotationSpec spec)
    {
        if (spec.Style == AnnotationStyle.Spotlight && spec.SpotlightCutouts is { Count: > 0 } cutouts)
        {
            int left = cutouts.Min(c => c.Left);
            int top = cutouts.Min(c => c.Top);
            int right = cutouts.Max(c => c.Right);
            int bottom = cutouts.Max(c => c.Bottom);
            return new PhysicalRect(left, top, Math.Max(16, right - left), Math.Max(16, bottom - top));
        }

        if (spec.Style is AnnotationStyle.Polyline or AnnotationStyle.Freehand && spec.PhysicalPoints is { Count: > 0 } pts)
        {
            int minX = pts.Min(p => p.X);
            int minY = pts.Min(p => p.Y);
            int maxX = pts.Max(p => p.X);
            int maxY = pts.Max(p => p.Y);
            return new PhysicalRect(minX - 12, minY - 12, Math.Max(24, (maxX - minX) + 24), Math.Max(24, (maxY - minY) + 24));
        }

        if (spec.Style == AnnotationStyle.Connector && spec.FromPhysicalX.HasValue && spec.FromPhysicalY.HasValue)
        {
            int left = Math.Min(spec.PhysicalX, spec.FromPhysicalX.Value) - 16;
            int top = Math.Min(spec.PhysicalY, spec.FromPhysicalY.Value) - 16;
            int right = Math.Max(spec.PhysicalX, spec.FromPhysicalX.Value) + 16;
            int bottom = Math.Max(spec.PhysicalY, spec.FromPhysicalY.Value) + 16;
            return new PhysicalRect(left, top, Math.Max(32, right - left), Math.Max(32, bottom - top));
        }

        if (spec.Style == AnnotationStyle.Step)
        {
            return new PhysicalRect(spec.PhysicalX - 20, spec.PhysicalY - 20, 40, 40);
        }

        if (spec.PhysicalWidth > 0 && spec.PhysicalHeight > 0)
        {
            return new PhysicalRect(spec.PhysicalX, spec.PhysicalY, spec.PhysicalWidth, spec.PhysicalHeight);
        }

        return new PhysicalRect(spec.PhysicalX - 24, spec.PhysicalY - 24, 48, 48);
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
        double belowAnchorY,
        bool isLightBackground = false)
    {
        var badge = CreateLabelBadge(label, strokeColor, isLightBackground);
        badge.Measure(new Size(400, 100));
        DipRect badgeRect = AnnotationGeometry.ComputeBadgeRect(
            preferredLeft,
            aboveAnchorY,
            belowAnchorY,
            badge.DesiredSize.Width,
            badge.DesiredSize.Height,
            GetCanvasDipBounds(),
            _activeApprovalCanvasDipRect);

        Canvas.SetLeft(badge, badgeRect.Left);
        Canvas.SetTop(badge, badgeRect.Top);
        container.Children.Add(badge);
    }

    private static Border CreateLabelBadge(string text, Color accentColor, bool isLightBackground = false)
    {
        string clean = text.Length > 52 ? text[..49] + "..." : text;
        Color inkAccent = GetInkAccentColor(accentColor, isLightBackground);
        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(isLightBackground
                ? Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xEA, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(isLightBackground ? (byte)0x88 : (byte)0xCC, inkAccent.R, inkAccent.G, inkAccent.B)),
            BorderThickness = new Thickness(1.1),
            Effect = new DropShadowEffect
            {
                Color = isLightBackground ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black,
                BlurRadius = 8,
                ShadowDepth = 2,
                Opacity = isLightBackground ? 0.14 : 0.45
            },
            Child = new TextBlock
            {
                Text = clean,
                Foreground = isLightBackground ? new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)) : Brushes.White,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private static Color GetInkAccentColor(Color accent, bool isLightBackground)
    {
        if (!isLightBackground)
        {
            return accent;
        }

        // Deepen bright pastel accents for crisp WCAG-AA ink contrast over white documents.
        return Color.FromRgb(
            (byte)Math.Round(accent.R * 0.62),
            (byte)Math.Round(accent.G * 0.62),
            (byte)Math.Round(accent.B * 0.68));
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
        fadeAnim.Completed += (_, _) =>
        {
            AnnotationCanvas.Children.Remove(element);
            _transientModelVisuals.Remove(element);
        };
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
