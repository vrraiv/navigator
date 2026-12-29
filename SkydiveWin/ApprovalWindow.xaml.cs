using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SkydiveWin.Interop;
using SkydiveWin.Services;

namespace SkydiveWin;

/// <summary>
/// Separate small interactive HWND with WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW and WDA_EXCLUDEFROMCAPTURE.
/// Renders above the click-through OverlayWindow without stealing foreground focus or appearing in screenshots.
/// </summary>
public partial class ApprovalWindow : Window
{
    private readonly TaskCompletionSource<ApprovalDecision> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _countdownTimer;
    private int _remainingSeconds;
    private bool _fullCommandReviewed = true;
    private bool _isExpanded;
    private bool _isClosed;
    private IntPtr _hwnd;
    private (Rect Dip, PhysicalRect? Phys)? _lastNotifiedBounds;

    public ApprovalWindow(ApprovalRequest request)
    {
        InitializeComponent();

        TitleText.Text = string.IsNullOrWhiteSpace(request.Title)
            ? "Review action before continuing"
            : request.Title;
        RawCommandBox.Text = request.RawCommand;
        RawCommandHeaderText.Text = ApprovalCardText.ContentHeader(request);
        ReasonText.Text = request.Reason;

        if (ApprovalCardText.TargetLine(request) is { } targetLine)
        {
            PathsText.Text = targetLine;
            PathsText.Visibility = Visibility.Visible;
        }
        else
        {
            PathsText.Visibility = Visibility.Collapsed;
        }

        if (request.IsReversible)
        {
            ReversibilityText.Text = ApprovalCardText.UndoNote(request);
            ReversibilityBadge.Background = new SolidColorBrush(Color.FromRgb(0x06, 0x4E, 0x3B));
            ReversibilityBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            ReversibilityText.Foreground = new SolidColorBrush(Color.FromRgb(0xA7, 0xF3, 0xD0));
        }
        else
        {
            ReversibilityText.Text = ApprovalCardText.UndoNote(request);
        }

        _remainingSeconds = request.TimeoutSeconds <= 0
            ? 0
            : Math.Clamp(request.TimeoutSeconds, 10, 600);
        CountdownText.Text = FormatCountdown(_remainingSeconds);
        if (_remainingSeconds <= 0)
        {
            CountdownText.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        }

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _countdownTimer.Tick += OnCountdownTick;

        Loaded += OnLoaded;
        SizeChanged += OnWindowBoundsChanged;
        LocationChanged += OnWindowBoundsChanged;
        Closed += OnClosed;
    }

    public Task<ApprovalDecision> DecisionTask => _tcs.Task;
    public event Action<Rect?, PhysicalRect?>? BoundsChanged;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Interactive (NOT WS_EX_TRANSPARENT), non-activating so the target app keeps focus, hidden from Alt+Tab.
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        // Never visible in screenshots sent to the model.
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateCommandOverflowState();
        PositionAboveOverlayPill();
        BringAboveOverlay();
        if (_remainingSeconds > 0)
        {
            _countdownTimer.Start();
        }
    }

    private void RawCommandBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        bool hasOverflow = e.ExtentHeight > e.ViewportHeight + 2.0;
        if (hasOverflow)
        {
            ExpandCommandButton.Visibility = Visibility.Visible;
            bool atBottom = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 4.0;
            if (atBottom)
            {
                _fullCommandReviewed = true;
            }
        }
        else
        {
            _fullCommandReviewed = true;
            if (!_isExpanded)
            {
                ExpandCommandButton.Visibility = Visibility.Collapsed;
            }
        }

        UpdateApproveGateUi();
    }

    private void UpdateCommandOverflowState()
    {
        UpdateLayout();
        bool hasOverflow = RawCommandBox.ExtentHeight > RawCommandBox.ViewportHeight + 2.0;
        _fullCommandReviewed = !hasOverflow;
        ExpandCommandButton.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        UpdateApproveGateUi();
    }

    private void UpdateApproveGateUi()
    {
        ApproveButton.IsEnabled = _fullCommandReviewed;
        ScrollNoticeText.Visibility = _fullCommandReviewed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ExpandCommandButton_Click(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        MaxHeight = _isExpanded ? 680 : 420;
        RawCommandContainer.MaxHeight = _isExpanded ? 420 : 150;
        ExpandCommandButton.Content = _isExpanded ? "Collapse" : "Expand";
        UpdateLayout();
        if (RawCommandBox.ExtentHeight <= RawCommandBox.ViewportHeight + 2.0)
        {
            _fullCommandReviewed = true;
        }
        UpdateApproveGateUi();
        PositionAboveOverlayPill();
    }

    private void OnWindowBoundsChanged(object? sender, EventArgs e)
    {
        if (IsLoaded && !_isClosed)
        {
            NotifyBoundsChanged();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsLoaded && !_isClosed)
        {
            PositionAboveOverlayPill();
        }
    }

    private void PositionAboveOverlayPill()
    {
        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 16, workArea.Right - ActualWidth - 20);
        Top = Math.Max(workArea.Top + 16, workArea.Bottom - ActualHeight - 76);
        NotifyBoundsChanged();
    }

    private void NotifyBoundsChanged()
    {
        if (_isClosed || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var dipRect = new Rect(Left, Top, ActualWidth, ActualHeight);
        PhysicalRect? physRect = null;
        if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var wr) && wr.Width > 0 && wr.Height > 0)
        {
            physRect = new PhysicalRect(wr.Left, wr.Top, wr.Width, wr.Height);
        }

        if (_lastNotifiedBounds is { } prev && prev.Dip == dipRect && prev.Phys == physRect)
        {
            return;
        }

        _lastNotifiedBounds = (dipRect, physRect);
        BoundsChanged?.Invoke(dipRect, physRect);
    }

    private void BringAboveOverlay()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        // Later HWND_TOPMOST SetWindowPos lands above OverlayWindow without stealing focus.
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            Resolve(approved: false, "Timed out (default deny)");
            return;
        }

        CountdownText.Text = FormatCountdown(_remainingSeconds);
    }

    public static string FormatCountdown(int remainingSeconds)
    {
        if (remainingSeconds <= 0)
        {
            return "Waiting for you";
        }

        if (remainingSeconds >= 60)
        {
            int mins = remainingSeconds / 60;
            int secs = remainingSeconds % 60;
            return $"Cancels in {mins}:{secs:D2}";
        }

        return $"Cancels in {remainingSeconds}s";
    }

    public void Resolve(bool approved, string source)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => Resolve(approved, source));
            return;
        }

        if (approved && !_fullCommandReviewed)
        {
            // Refuse keyboard/click approval until long command text has been scrolled into view.
            ScrollNoticeText.Visibility = Visibility.Visible;
            return;
        }

        if (_tcs.TrySetResult(new ApprovalDecision(approved, source)))
        {
            _countdownTimer.Stop();
            Close();
        }
    }

    private void ApproveButton_Click(object sender, RoutedEventArgs e) =>
        Resolve(approved: true, "Overlay Approve button");

    private void DenyButton_Click(object sender, RoutedEventArgs e) =>
        Resolve(approved: false, "Overlay Deny button");

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        SizeChanged -= OnWindowBoundsChanged;
        LocationChanged -= OnWindowBoundsChanged;
        _countdownTimer.Stop();
        BoundsChanged?.Invoke(null, null);
        _tcs.TrySetResult(new ApprovalDecision(false, "Approval card closed"));
    }
}
