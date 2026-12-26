using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly IScreenCaptureService? _screenCapture;
    private readonly OverlayWindow _overlayWindow;
    private readonly AnnotationDismissBar _dismissBar;
    private readonly KillSwitchService _killSwitch;
    private readonly TrayIconService _trayIcon;
    private readonly VoiceService _voiceService;
    private readonly bool _ownsVoiceService;
    private readonly List<string> _activityEntries = new();
    private readonly DispatcherTimer _foregroundTracker;
    private readonly string _logFilePath;

    private const long MicTapToggleThresholdMs = 300;
    private const double CompactWindowHeight = 122;

    private IAgentController? _agentController;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _voiceCts;
    private SelectedScreenRegion? _pendingRegion;
    private string? _activePttSource;
    private bool _isVoiceListening;
    private bool _isVoiceToggleMode;
    private bool _isVoiceTranscribing;
    private bool _isRegionSelecting;
    private bool _isCompactMode;
    private double _expandedHeight = 320;
    private long _micPressTickMs;
    private IntPtr _hwnd;
    private IntPtr _lastExternalForegroundWindow;

    public MainWindow()
        : this(AppSettings.Load(), null, null, null)
    {
    }

    public MainWindow(
        AppSettings settings,
        IAgentController? agentController,
        VoiceService? voiceService = null,
        IScreenCaptureService? screenCapture = null)
    {
        InitializeComponent();

        _settings = settings;
        _screenCapture = screenCapture;
        _overlayWindow = new OverlayWindow();
        _dismissBar = new AnnotationDismissBar();
        _killSwitch = new KillSwitchService(_settings.PushToTalkHotkey);
        _trayIcon = new TrayIconService();
        _ownsVoiceService = voiceService is null;
        _voiceService = voiceService ?? new VoiceService(_settings.WhisperModel);
        _logFilePath = ResolveSessionLogFilePath();

        string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
        ConfirmVoiceCheckBox.IsChecked = _settings.ConfirmVoiceBeforeSend;
        MicButton.ToolTip = $"Click to toggle, or hold {pttDisplay} to speak";
        SelectAreaButton.ToolTip = $"Select an area on screen ({_settings.RegionSelectHotkey})";
        AmbientHideButton.ToolTip = $"Hide to tray ({_settings.ToggleWindowHotkey} to reopen)";
        ClearPinsButton.ToolTip = $"Remove pinned highlights ({_settings.ClearAnnotationsHotkey})";
        ShortcutHintText.Text = $"Hold {pttDisplay} to speak · {_settings.RegionSelectHotkey} to select area · Esc×2 to stop";

        if (agentController is not null)
        {
            AttachAgentController(agentController);
        }

        _voiceService.LogMessage += OnVoiceServiceLog;
        _voiceService.InputLevelChanged += OnVoiceInputLevelChanged;
        _killSwitch.Triggered += OnKillSwitchTriggered;
        _killSwitch.PushToTalkPressed += OnGlobalPushToTalkPressed;
        _killSwitch.PushToTalkReleased += OnGlobalPushToTalkReleased;
        _killSwitch.ClearAnnotationsKeyPressed += OnClearAnnotationsRequested;

        _overlayWindow.PersistentAnnotationCountChanged += OnPersistentAnnotationCountChanged;
        _dismissBar.ClearRequested += OnClearAnnotationsRequested;

        _trayIcon.IsWindowVisibleProvider = () => IsVisible && WindowState != WindowState.Minimized;
        _trayIcon.IsDryRunEnabledProvider = () => DryRunCheckBox.IsChecked == true;
        _trayIcon.PinnedCountProvider = () => _overlayWindow.PersistentAnnotationCount;
        _trayIcon.ToggleWindowRequested += ToggleAmbientVisibility;
        _trayIcon.RegionSelectRequested += () => _ = BeginRegionSelectionAsync();
        _trayIcon.ClearPinsRequested += OnClearAnnotationsRequested;
        _trayIcon.ToggleDryRunRequested += () => DryRunCheckBox.IsChecked = !(DryRunCheckBox.IsChecked == true);
        _trayIcon.ExitRequested += Close;

        _foregroundTracker = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _foregroundTracker.Tick += TrackExternalForegroundWindow;

        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closed += OnClosed;
    }

    public IntPtr Handle => _hwnd;
    public OverlayWindow Overlay => _overlayWindow;
    public KillSwitchService KillSwitch => _killSwitch;
    public bool IsExcludedFromCapture { get; private set; }

    public void AttachAgentController(IAgentController controller)
    {
        if (_agentController is not null)
        {
            _agentController.LogMessage -= WriteDiagnosticLog;
            _agentController.ActivityMessage -= AppendActivity;
            _agentController.StateChanged -= OnAgentStateChanged;
        }

        _agentController = controller;
        _agentController.LogMessage += WriteDiagnosticLog;
        _agentController.ActivityMessage += AppendActivity;
        _agentController.StateChanged += OnAgentStateChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Keep maximized mode cleanly above the Windows taskbar for borderless transparent windows.
        MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;

        // Keep MainWindow visible to user screenshot tools while idle;
        // exclude from screen captures automatically while an agent run is executing.
        SetCaptureExclusion(exclude: false);

        string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
        _trayIcon.Attach(_hwnd, $"Navigator · Hold {pttDisplay} to speak");

        if (!_trayIcon.RegisterToggleHotkey(_settings.ToggleWindowHotkey))
        {
            WriteDiagnosticLog($"Toggle hotkey '{_settings.ToggleWindowHotkey}' unavailable; tray icon remains active.");
        }

        if (!_trayIcon.RegisterRegionSelectHotkey(_settings.RegionSelectHotkey))
        {
            WriteDiagnosticLog($"Region select hotkey '{_settings.RegionSelectHotkey}' unavailable.");
        }

        PositionFloatingBar();
    }

    public bool SetCaptureExclusion(bool exclude)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        uint affinity = exclude
            ? NativeMethods.WDA_EXCLUDEFROMCAPTURE
            : NativeMethods.WDA_NONE;
        bool ok = NativeMethods.SetWindowDisplayAffinity(_hwnd, affinity);
        IsExcludedFromCapture = exclude && ok;
        return ok;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _overlayWindow.Show();
        _overlayWindow.UpdateStatus(AgentRunState.Idle, 0.0, false);

        _killSwitch.Install();
        _foregroundTracker.Start();

        bool hasKey = !string.IsNullOrWhiteSpace(AppSettings.ResolveAnthropicApiKey());
        WriteDiagnosticLog($"Navigator ready · Model: {_settings.Model} · MaxTurns: {_settings.MaxTurns}");
        WriteDiagnosticLog($"Voice: {_voiceService.HardwareSummary}");

        string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
        if (!hasKey)
        {
            AppendActivity("Assistant key not configured yet — add your key in settings to get started.");
        }
        else
        {
            AppendActivity($"Ready — hold {pttDisplay} to speak, press {_settings.RegionSelectHotkey} to select an area, or type a request.");
        }

        UpdateInfoPopover(_agentController?.SessionUsage ?? TokenUsageSnapshot.Zero);

        InstructionTextBox.Focus();

        bool isVerificationRun = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--verify-overlay", StringComparison.OrdinalIgnoreCase)
                   || a.Equals("--verify-live", StringComparison.OrdinalIgnoreCase));
        if (_settings.StartMinimizedToTray && !isVerificationRun)
        {
            HideToTray(showToast: true);
        }
    }

    private void PositionFloatingBar()
    {
        var workArea = SystemParameters.WorkArea;
        double targetWidth = Math.Clamp(Math.Round(workArea.Width * 0.58), MinWidth, Math.Max(MinWidth, Math.Min(860, workArea.Width - 32)));
        double targetHeight = Math.Clamp(320, MinHeight, Math.Max(MinHeight, workArea.Height - 48));

        Width = targetWidth;
        Height = targetHeight;
        Left = Math.Max(workArea.Left + 16, workArea.Left + (workArea.Width - targetWidth) / 2.0);
        Top = Math.Max(workArea.Top + 12, workArea.Top + 16);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        MaximizeRestoreButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private void TrackExternalForegroundWindow(object? sender, EventArgs e)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd || fg == _overlayWindow.Handle)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
        if (pid != (uint)Environment.ProcessId && NativeMethods.IsWindowVisible(fg))
        {
            _lastExternalForegroundWindow = fg;
        }
    }

    private void OnPersistentAnnotationCountChanged(int count)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _killSwitch.SetPinnedAnnotationsActive(count > 0);
            _dismissBar.UpdatePinCount(count, _settings.ClearAnnotationsHotkey);
            ClearPinsButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearPinsButton.Content = count == 1 ? "Clear 1 highlight" : $"Clear {count} highlights";
            UpdateInfoPopover(_agentController?.SessionUsage ?? TokenUsageSnapshot.Zero);
        });
    }

    private void OnClearAnnotationsRequested()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_overlayWindow.PersistentAnnotationCount > 0)
            {
                _overlayWindow.ClearPersistentAnnotations();
                AppendActivity("Cleared pinned highlights.");
            }
        });
    }

    private void ClearPinsButton_Click(object sender, RoutedEventArgs e)
    {
        OnClearAnnotationsRequested();
    }

    private void SelectAreaButton_Click(object sender, RoutedEventArgs e)
    {
        _ = BeginRegionSelectionAsync();
    }

    private void ClearRegionButton_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingRegion();
    }

    private void ClearPendingRegion()
    {
        _pendingRegion = null;
        RegionChipBorder.Visibility = Visibility.Collapsed;
        _overlayWindow.ClearSelectedRegionFrame();
    }

    private async Task BeginRegionSelectionAsync()
    {
        if (_isRegionSelecting || _runCts is not null || _screenCapture is null)
        {
            return;
        }

        _isRegionSelecting = true;
        bool wasVisible = IsVisible && WindowState != WindowState.Minimized;

        try
        {
            ClearPendingRegion();

            if (wasVisible)
            {
                Hide();
                await Task.Delay(60);
            }

            var selector = new RegionSelectWindow();
            bool? ok = selector.ShowDialog();
            _killSwitch.ResetEscapeDoubleTap();

            if (ok == true && selector.SelectedPhysicalRect is { } rect && rect.Width >= 24 && rect.Height >= 24)
            {
                // Allow a brief frame for the selection window to close cleanly before hit-testing.
                await Task.Delay(50);

                int centerX = rect.Left + rect.Width / 2;
                int centerY = rect.Top + rect.Height / 2;
                IntPtr hitHwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = centerX, Y = centerY });
                IntPtr anchorHwnd = hitHwnd != IntPtr.Zero ? NativeMethods.GetRootWindow(hitHwnd) : _lastExternalForegroundWindow;
                NativeMethods.GetWindowThreadProcessId(anchorHwnd, out uint hitPid);
                if (hitPid == (uint)Environment.ProcessId)
                {
                    anchorHwnd = _lastExternalForegroundWindow;
                }

                string winTitle = anchorHwnd != IntPtr.Zero ? NativeMethods.GetWindowTitle(anchorHwnd) : string.Empty;

                // Defer actual pixel capture until Turn 1 so the crop matches the fresh full-screen frame atomically.
                _pendingRegion = new SelectedScreenRegion(
                    rect.Left,
                    rect.Top,
                    rect.Width,
                    rect.Height,
                    CropFrame: null,
                    AnchorWindowHandle: anchorHwnd,
                    WindowTitle: winTitle);

                _overlayWindow.ShowSelectedRegionFrame(rect.Left, rect.Top, rect.Width, rect.Height);
                RegionChipBorder.Visibility = Visibility.Visible;
                RegionChipText.Text = "Area selected";

                string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
                AppendActivity($"Area selected — hold {pttDisplay} to ask about it, or type below.");
                WriteDiagnosticLog($"Selected region ({rect.Left},{rect.Top}) {rect.Width}x{rect.Height} on '{winTitle}' (fresh capture deferred to turn 1)");

                Show();
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }

                Activate();
                InstructionTextBox.Focus();
            }
            else if (wasVisible)
            {
                Show();
                Activate();
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"Region selection error: {ex.Message}");
            AppendActivity(UserFacingFormatter.FormatError(ex));
            if (wasVisible && !IsVisible)
            {
                Show();
            }
        }
        finally
        {
            _isRegionSelecting = false;
        }
    }

    private void CaptionBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            MaximizeRestoreButton_Click(sender, e);
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
                // Ignore if mouse button released before DragMove started.
            }
        }
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            return;
        }

        Width = Math.Max(MinWidth, Width + e.HorizontalChange);
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (WindowState == WindowState.Maximized || _isCompactMode)
        {
            return;
        }

        Height = Math.Max(MinHeight, Height + e.VerticalChange);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeRight_DragDelta(sender, e);
        ResizeBottom_DragDelta(sender, e);
    }

    private void CompactToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetCompactMode(!_isCompactMode);
    }

    private void AmbientHideButton_Click(object sender, RoutedEventArgs e)
    {
        HideToTray(showToast: true);
    }

    public void SetCompactMode(bool compact)
    {
        if (_isCompactMode == compact)
        {
            return;
        }

        _isCompactMode = compact;
        if (compact)
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
            }

            _expandedHeight = Math.Max(MinHeight, ActualHeight > CompactWindowHeight + 40 ? ActualHeight : 320);
            OptionsPanel.Visibility = Visibility.Collapsed;
            ActionLogBorder.Visibility = Visibility.Collapsed;
            MinHeight = CompactWindowHeight;
            Height = CompactWindowHeight;
            CompactToggleButton.Content = "▾";
            CompactToggleButton.ToolTip = "Expand";
        }
        else
        {
            OptionsPanel.Visibility = Visibility.Visible;
            ActionLogBorder.Visibility = Visibility.Visible;
            MinHeight = 230;
            Height = Math.Max(230, _expandedHeight);
            CompactToggleButton.Content = "▴";
            CompactToggleButton.ToolTip = "Compact mode";
        }
    }

    public void HideToTray(bool showToast = false)
    {
        Hide();
        if (showToast)
        {
            string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
            _overlayWindow.ShowToast(
                "Running in background",
                $"Hold {pttDisplay} to speak · {_settings.ToggleWindowHotkey} to reopen",
                OverlayAccent.Annotation,
                durationMs: 3200);
        }
    }

    private void ToggleAmbientVisibility()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            HideToTray(showToast: false);
        }
        else
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
            InstructionTextBox.Focus();
            InstructionTextBox.SelectAll();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void InstructionTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(InstructionTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void InstructionTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (_runCts is null)
            {
                _ = StartAgentRunAsync();
            }
        }
    }

    private void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts is not null)
        {
            _killSwitch.TriggerManual("Stopped");
        }
        else if (!_isVoiceListening && !_isVoiceTranscribing)
        {
            _ = StartAgentRunAsync();
        }
    }

    private void MicButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!MicButton.IsEnabled || _runCts is not null || _isVoiceTranscribing)
        {
            return;
        }

        e.Handled = true;

        if (_isVoiceListening && _isVoiceToggleMode)
        {
            _isVoiceToggleMode = false;
            _ = EndPushToTalkAsync("button");
            return;
        }

        _micPressTickMs = Environment.TickCount64;
        MicButton.CaptureMouse();
        BeginPushToTalk("button");
    }

    private void MicButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (MicButton.IsMouseCaptured)
        {
            MicButton.ReleaseMouseCapture();
        }

        if (_isVoiceListening && _activePttSource == "button" && !_isVoiceToggleMode)
        {
            e.Handled = true;
            long heldMs = Environment.TickCount64 - _micPressTickMs;
            if (heldMs < MicTapToggleThresholdMs)
            {
                _isVoiceToggleMode = true;
                AppendActivity("Listening — click the mic again when you're finished.");
                return;
            }

            _ = EndPushToTalkAsync("button");
        }
    }

    private void MicButton_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isVoiceListening && _activePttSource == "button" && !_isVoiceToggleMode)
        {
            long heldMs = Environment.TickCount64 - _micPressTickMs;
            if (heldMs >= MicTapToggleThresholdMs)
            {
                _ = EndPushToTalkAsync("button");
            }
        }
    }

    private void OnVoiceServiceLog(string rawMessage)
    {
        WriteDiagnosticLog($"Voice: {rawMessage}");
        string friendly = UserFacingFormatter.FormatFriendlyVoiceSetupNote(rawMessage);
        if (!string.IsNullOrEmpty(friendly))
        {
            AppendActivity(friendly);
        }
    }

    private void OnVoiceInputLevelChanged(double level)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isVoiceListening)
            {
                MicLevelBar.Visibility = Visibility.Collapsed;
                MicLevelScale.ScaleX = 0.05;
                return;
            }

            MicLevelBar.Visibility = Visibility.Visible;
            MicLevelScale.ScaleX = Math.Clamp(0.08 + level * 0.92, 0.08, 1.0);
            _overlayWindow.UpdateListeningLevel(level);
        });
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts is null && _agentController?.CanContinue == true)
        {
            _ = ContinueAgentRunAsync();
        }
    }

    private void OnGlobalPushToTalkPressed()
    {
        Dispatcher.InvokeAsync(() => BeginPushToTalk("hotkey"));
    }

    private void OnGlobalPushToTalkReleased()
    {
        Dispatcher.InvokeAsync(() => _ = EndPushToTalkAsync("hotkey"));
    }

    private void BeginPushToTalk(string source)
    {
        if (_runCts is not null || _isVoiceListening || _isVoiceTranscribing || _isRegionSelecting)
        {
            return;
        }

        try
        {
            if (!_voiceService.StartRecording())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"Microphone error: {ex.Message}");
            AppendActivity("Could not access your microphone. Check your audio input device and try again.");
            return;
        }

        _isVoiceListening = true;
        _activePttSource = source;

        var usage = _agentController?.SessionUsage ?? TokenUsageSnapshot.Zero;
        bool dryRun = DryRunCheckBox.IsChecked == true;
        _overlayWindow.UpdateStatus(AgentRunState.Listening, usage.EstimatedCostUsd, dryRun);
        UpdateHeaderState(AgentRunState.Listening, dryRun);
        UpdateMicButtonVisual();
        WriteDiagnosticLog($"Listening started ({source}).");
    }

    private async Task EndPushToTalkAsync(string source)
    {
        if (!_isVoiceListening || _activePttSource != source)
        {
            return;
        }

        _isVoiceListening = false;
        _isVoiceToggleMode = false;
        _activePttSource = null;
        _isVoiceTranscribing = true;
        MicLevelBar.Visibility = Visibility.Collapsed;
        MicLevelScale.ScaleX = 0.05;

        var usage = _agentController?.SessionUsage ?? TokenUsageSnapshot.Zero;
        bool dryRun = DryRunCheckBox.IsChecked == true;
        _overlayWindow.UpdateStatus(AgentRunState.Transcribing, usage.EstimatedCostUsd, dryRun);
        UpdateHeaderState(AgentRunState.Transcribing, dryRun);
        UpdateMicButtonVisual();

        var localCts = new CancellationTokenSource();
        _voiceCts = localCts;
        _killSwitch.AttachCancellationSource(localCts);

        string transcript = string.Empty;
        bool cancelled = false;
        Exception? failure = null;

        try
        {
            transcript = await _voiceService.StopRecordingAndTranscribeAsync(localCts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (ReferenceEquals(_voiceCts, localCts))
            {
                _killSwitch.AttachCancellationSource(null);
                _voiceCts = null;
            }

            localCts.Dispose();
            _isVoiceTranscribing = false;
            UpdateMicButtonVisual();
        }

        usage = _agentController?.SessionUsage ?? TokenUsageSnapshot.Zero;
        dryRun = DryRunCheckBox.IsChecked == true;

        if (cancelled)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            AppendActivity("Listening cancelled.");
            return;
        }

        if (failure is not null)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            WriteDiagnosticLog($"Voice transcription failed: {failure.Message}");
            AppendActivity("Couldn't transcribe that recording — please try again.");
            return;
        }

        if (string.IsNullOrWhiteSpace(transcript))
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            AppendActivity("Didn't hear any speech — try speaking a little closer to the mic.");
            return;
        }

        InstructionTextBox.Text = transcript;
        WriteDiagnosticLog($"Voice transcript: \"{transcript}\"");
        AppendActivity($"Heard: \"{transcript}\"");

        if (ConfirmVoiceCheckBox.IsChecked == true)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            InstructionTextBox.Focus();
            InstructionTextBox.CaretIndex = InstructionTextBox.Text.Length;
            AppendActivity("Edit if needed, then press Enter or click Go.");
            return;
        }

        await StartAgentRunAsync();
    }

    private async Task StartAgentRunAsync()
    {
        string instruction = InstructionTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(instruction))
        {
            AppendActivity("Type a request or hold the mic to speak.");
            InstructionTextBox.Focus();
            return;
        }

        if (_agentController is null)
        {
            WriteDiagnosticLog("Agent controller is not wired up yet.");
            return;
        }

        bool dryRun = DryRunCheckBox.IsChecked == true;
        IntPtr targetHwnd = _lastExternalForegroundWindow;
        SelectedScreenRegion? region = _pendingRegion;
        ClearPendingRegion();

        _runCts = new CancellationTokenSource();
        _killSwitch.AttachCancellationSource(_runCts);
        SetRunningUiState(true);

        // Hide MainWindow from DWM screen capture for the duration of the run,
        // and wait two DWM frames before the first screenshot.
        SetCaptureExclusion(exclude: true);

        IntPtr focusTarget = region is { AnchorWindowHandle: var ah } && ah != IntPtr.Zero ? ah : targetHwnd;
        if (!dryRun && focusTarget != IntPtr.Zero && NativeMethods.IsWindowVisible(focusTarget))
        {
            NativeMethods.SetForegroundWindow(focusTarget);
        }

        await Task.Delay(40);

        try
        {
            await _agentController.RunAsync(instruction, dryRun, targetHwnd, _runCts.Token, region);
        }
        catch (OperationCanceledException)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            AppendActivity("Stopped.");
        }
        catch (Exception ex)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            WriteDiagnosticLog($"Run error: {ex}");
            string friendly = UserFacingFormatter.FormatError(ex);
            AppendActivity(friendly);
            _overlayWindow.ShowToast("Something went wrong", friendly, OverlayAccent.DryRun, durationMs: 5000);
        }
        finally
        {
            SetCaptureExclusion(exclude: false);
            _killSwitch.AttachCancellationSource(null);
            _runCts?.Dispose();
            _runCts = null;
            SetRunningUiState(false);
        }
    }

    private async Task ContinueAgentRunAsync()
    {
        if (_agentController is null || !_agentController.CanContinue)
        {
            return;
        }

        bool dryRun = DryRunCheckBox.IsChecked == true;
        IntPtr targetHwnd = _lastExternalForegroundWindow;

        _runCts = new CancellationTokenSource();
        _killSwitch.AttachCancellationSource(_runCts);
        SetRunningUiState(true);
        SetCaptureExclusion(exclude: true);

        if (!dryRun && targetHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(targetHwnd))
        {
            NativeMethods.SetForegroundWindow(targetHwnd);
        }

        await Task.Delay(40);

        try
        {
            await _agentController.ContinueAsync(_runCts.Token);
        }
        catch (OperationCanceledException)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            AppendActivity("Stopped.");
        }
        catch (Exception ex)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            WriteDiagnosticLog($"Continue error: {ex}");
            string friendly = UserFacingFormatter.FormatError(ex);
            AppendActivity(friendly);
            _overlayWindow.ShowToast("Something went wrong", friendly, OverlayAccent.DryRun, durationMs: 5000);
        }
        finally
        {
            SetCaptureExclusion(exclude: false);
            _killSwitch.AttachCancellationSource(null);
            _runCts?.Dispose();
            _runCts = null;
            SetRunningUiState(false);
        }
    }

    private void OnKillSwitchTriggered(string reason)
    {
        Dispatcher.InvokeAsync(() =>
        {
            bool wasActive = _runCts is not null || _voiceCts is not null || _isVoiceListening || _isVoiceTranscribing;
            if (_isVoiceListening)
            {
                _voiceService.CancelRecording();
                _isVoiceListening = false;
                _isVoiceToggleMode = false;
                _activePttSource = null;
                MicLevelBar.Visibility = Visibility.Collapsed;
                UpdateMicButtonVisual();
            }

            _overlayWindow.ClearAnnotations();
            if (!wasActive)
            {
                return;
            }

            double cost = _agentController?.SessionUsage.EstimatedCostUsd ?? 0.0;
            bool dryRun = DryRunCheckBox.IsChecked == true;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            WriteDiagnosticLog($"[KILL SWITCH] {reason}");
            AppendActivity("Stopped.");
        });
    }

    private void OnAgentStateChanged(AgentRunState state, TokenUsageSnapshot usage, bool dryRun)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnAgentStateChanged(state, usage, dryRun));
            return;
        }

        _overlayWindow.UpdateStatus(state, usage.EstimatedCostUsd, dryRun);
        UpdateHeaderState(state, dryRun);
        UpdateInfoPopover(usage);
    }

    private void UpdateInfoPopover(TokenUsageSnapshot usage)
    {
        InfoSpendText.Text = usage.LastTurnCostUsd > 0 && usage.TurnCount > 1
            ? $"${usage.EstimatedCostUsd:F4} (+${usage.LastTurnCostUsd:F4})"
            : $"${usage.EstimatedCostUsd:F4}";

        if (usage.LastTurnTokensPerSecond > 0)
        {
            double secs = usage.LastTurnDurationMs / 1000.0;
            InfoSpeedText.Text = $"{usage.LastTurnTokensPerSecond:F1} tok/s · {secs:F1}s";
        }
        else
        {
            InfoSpeedText.Text = "—";
        }

        long totalIn = usage.InputTokens + usage.CacheCreationInputTokens + usage.CacheReadInputTokens;
        InfoCacheText.Text = totalIn > 0
            ? $"{usage.CacheHitRatio * 100.0:F0}% cached"
            : "—";

        string stepsText = usage.TurnCount == 1 ? "1 step" : $"{usage.TurnCount} steps";
        InfoActivityText.Text = usage.FastPathCount > 0
            ? $"{stepsText} · {usage.FastPathCount} instant"
            : stepsText;

        int pins = _overlayWindow.PersistentAnnotationCount;
        InfoPinsText.Text = pins == 0 ? "None" : pins == 1 ? "1 active" : $"{pins} active";

        bool usesGpu = _voiceService.HardwareSummary.Contains("CUDA", StringComparison.OrdinalIgnoreCase)
                    && !_voiceService.HardwareSummary.Contains("CPU", StringComparison.OrdinalIgnoreCase);
        InfoVoiceText.Text = usesGpu ? "Local · GPU" : "Local · CPU";
    }

    private void UpdateHeaderState(AgentRunState state, bool dryRun)
    {
        HeaderStateLabel.Text = state switch
        {
            AgentRunState.Idle => "Ready",
            AgentRunState.Listening => "Listening",
            AgentRunState.Transcribing => "Understanding...",
            AgentRunState.Thinking => dryRun ? "Previewing..." : "Working...",
            AgentRunState.Clicking => dryRun ? "Previewing click" : "Clicking",
            AgentRunState.Typing => dryRun ? "Previewing input" : "Typing",
            AgentRunState.Scrolling => dryRun ? "Previewing scroll" : "Scrolling",
            AgentRunState.Annotating => "Highlighting",
            AgentRunState.RunningCommand => dryRun ? "Previewing action" : "Working...",
            AgentRunState.Waiting => "Waiting...",
            AgentRunState.Stopped => "Stopped",
            _ => "Ready"
        };

        Color dot = state switch
        {
            AgentRunState.Listening => Color.FromRgb(0xF4, 0x3F, 0x5E),
            AgentRunState.Transcribing => Color.FromRgb(0xF5, 0x9E, 0x0B),
            AgentRunState.Thinking => Color.FromRgb(0x38, 0xBD, 0xF8),
            AgentRunState.Clicking => dryRun ? Color.FromRgb(0xFB, 0x92, 0x3C) : Color.FromRgb(0x22, 0xD3, 0xEE),
            AgentRunState.Typing => Color.FromRgb(0x34, 0xD3, 0x99),
            AgentRunState.Scrolling => Color.FromRgb(0xA7, 0x8B, 0xFA),
            AgentRunState.Annotating => Color.FromRgb(0xFB, 0xBF, 0x24),
            AgentRunState.RunningCommand => Color.FromRgb(0x81, 0x8C, 0xF8),
            AgentRunState.Stopped => Color.FromRgb(0xF8, 0x71, 0x71),
            _ => Color.FromRgb(0x38, 0xBD, 0xF8)
        };
        HeaderStatusDot.Fill = new SolidColorBrush(dot);
    }

    private void SetRunningUiState(bool running)
    {
        InstructionTextBox.IsEnabled = !running;
        SelectAreaButton.IsEnabled = !running;
        DryRunCheckBox.IsEnabled = !running;
        ConfirmVoiceCheckBox.IsEnabled = !running;
        ContinueButton.Visibility = !running && _agentController?.CanContinue == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateMicButtonVisual();

        if (running)
        {
            StartStopButton.Content = "Stop";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            StartStopButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        else
        {
            StartStopButton.Content = "Go";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(0x0E, 0xA5, 0xE9));
            StartStopButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        }
    }

    private void UpdateMicButtonVisual()
    {
        bool agentRunning = _runCts is not null;
        MicButton.IsEnabled = !agentRunning && !_isVoiceTranscribing;

        if (_isVoiceListening)
        {
            MicButton.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            MicButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            MicIconPath.Fill = Brushes.White;
        }
        else if (_isVoiceTranscribing)
        {
            MicButton.Background = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            MicButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            MicIconPath.Fill = Brushes.White;
        }
        else
        {
            MicButton.Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x17, 0x20, 0x33));
            MicButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x33, 0x4A));
            MicIconPath.Fill = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        }
    }

    /// <summary>
    /// Appends a clean, human-readable activity item to the UI feed (no technical telemetry).
    /// </summary>
    public void AppendActivity(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => AppendActivity(message));
            return;
        }

        _activityEntries.Add(message.Trim());
        while (_activityEntries.Count > 120)
        {
            _activityEntries.RemoveAt(0);
        }

        ActionLogTextBox.Text = string.Join(Environment.NewLine, _activityEntries);
        if (ActionLogTextBox.SelectionLength == 0)
        {
            ActionLogTextBox.CaretIndex = ActionLogTextBox.Text.Length;
            ActionLogTextBox.ScrollToEnd();
        }
    }

    /// <summary>
    /// Writes detailed diagnostic telemetry strictly to the disk log file (never cluttering visible UI).
    /// </summary>
    public void WriteDiagnosticLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        try
        {
            File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // Ignore disk logging failure.
        }
    }

    private static string ResolveSessionLogFilePath()
    {
        try
        {
            string baseDir = Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "SkydiveWin"))
                ? Directory.GetCurrentDirectory()
                : AppContext.BaseDirectory;
            string logDir = Path.Combine(baseDir, "logs");
            Directory.CreateDirectory(logDir);
            return Path.Combine(logDir, "navigator.log");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "navigator.log");
        }
    }

    /// <summary>
    /// If a target physical click point falls inside Navigator's own capture-excluded MainWindow,
    /// flip MainWindow between top and bottom of the work area so SendInput hits the underlying app instead of Navigator.
    /// </summary>
    public async Task<bool> EvadePhysicalPointIfNeededAsync(int physicalX, int physicalY)
    {
        if (_hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(_hwnd))
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return false;
        }

        const int pad = 8;
        bool inside = physicalX >= rect.Left - pad
                   && physicalX <= rect.Right + pad
                   && physicalY >= rect.Top - pad
                   && physicalY <= rect.Bottom + pad;

        if (!inside)
        {
            return false;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
            }

            var workArea = SystemParameters.WorkArea;
            double midY = workArea.Top + workArea.Height * 0.5;
            Top = Top < midY
                ? Math.Max(workArea.Top + 12, workArea.Bottom - ActualHeight - 16)
                : workArea.Top + 14;
        });

        await Task.Delay(35);
        return true;
    }

    public bool AreWindowControlsFullyWithinViewport()
    {
        UpdateLayout();
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return false;
        }

        FrameworkElement[] requiredControls =
        [
            InfoButton,
            MinimizeButton,
            MaximizeRestoreButton,
            CloseButton,
            StartStopButton,
            MicButton,
            SelectAreaButton,
            InstructionTextBox
        ];

        foreach (var ctrl in requiredControls)
        {
            if (ctrl.ActualWidth <= 0 || ctrl.ActualHeight <= 0)
            {
                return false;
            }

            Point tl = ctrl.TranslatePoint(new Point(0, 0), this);
            Point br = ctrl.TranslatePoint(new Point(ctrl.ActualWidth, ctrl.ActualHeight), this);
            if (tl.X < -1 || tl.Y < -1 || br.X > ActualWidth + 1 || br.Y > ActualHeight + 1)
            {
                return false;
            }
        }

        return true;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _foregroundTracker.Stop();
        _runCts?.Cancel();
        _voiceCts?.Cancel();
        _voiceService.CancelRecording();

        _voiceService.LogMessage -= OnVoiceServiceLog;
        _voiceService.InputLevelChanged -= OnVoiceInputLevelChanged;
        _killSwitch.Triggered -= OnKillSwitchTriggered;
        _killSwitch.PushToTalkPressed -= OnGlobalPushToTalkPressed;
        _killSwitch.PushToTalkReleased -= OnGlobalPushToTalkReleased;
        _killSwitch.ClearAnnotationsKeyPressed -= OnClearAnnotationsRequested;
        _overlayWindow.PersistentAnnotationCountChanged -= OnPersistentAnnotationCountChanged;
        _dismissBar.ClearRequested -= OnClearAnnotationsRequested;

        if (_agentController is not null)
        {
            _agentController.LogMessage -= WriteDiagnosticLog;
            _agentController.ActivityMessage -= AppendActivity;
            _agentController.StateChanged -= OnAgentStateChanged;
        }

        if (_ownsVoiceService)
        {
            _voiceService.Dispose();
        }

        _trayIcon.Dispose();
        _killSwitch.Dispose();

        _dismissBar.Close();

        if (_overlayWindow.IsLoaded)
        {
            _overlayWindow.Close();
        }
    }
}
