using System.IO;
using System.Text;
using System.Windows;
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
    private readonly OverlayWindow _overlayWindow;
    private readonly KillSwitchService _killSwitch;
    private readonly TrayIconService _trayIcon;
    private readonly VoiceService _voiceService;
    private readonly bool _ownsVoiceService;
    private readonly List<string> _logEntries = new();
    private readonly DispatcherTimer _foregroundTracker;
    private readonly string _logFilePath;

    private const long MicTapToggleThresholdMs = 300;
    private const double CompactWindowHeight = 104;

    private IAgentController? _agentController;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _voiceCts;
    private string? _activePttSource;
    private bool _isVoiceListening;
    private bool _isVoiceToggleMode;
    private bool _isVoiceTranscribing;
    private bool _isCompactMode;
    private double _expandedHeight = 340;
    private long _micPressTickMs;
    private IntPtr _hwnd;
    private IntPtr _lastExternalForegroundWindow;

    public MainWindow()
        : this(AppSettings.Load(), null, null)
    {
    }

    public MainWindow(AppSettings settings, IAgentController? agentController, VoiceService? voiceService = null)
    {
        InitializeComponent();

        _settings = settings;
        _overlayWindow = new OverlayWindow();
        _killSwitch = new KillSwitchService(_settings.PushToTalkHotkey);
        _trayIcon = new TrayIconService();
        _ownsVoiceService = voiceService is null;
        _voiceService = voiceService ?? new VoiceService(_settings.WhisperModel);
        _logFilePath = ResolveSessionLogFilePath();

        ModelBadgeText.Text = _settings.Model;
        ConfirmVoiceCheckBox.IsChecked = _settings.ConfirmVoiceBeforeSend;
        MicButton.ToolTip = $"Click to toggle, or hold to talk (hotkey: {_settings.PushToTalkHotkey})";
        AmbientHideButton.ToolTip = $"Hide to tray (Ambient mode · {_settings.ToggleWindowHotkey} to show)";
        ShortcutHintText.Text = $"PTT: {_settings.PushToTalkHotkey} · Show/Hide: {_settings.ToggleWindowHotkey} · Stop: Ctrl+Shift+Esc / Esc×2";

        if (agentController is not null)
        {
            AttachAgentController(agentController);
        }

        _voiceService.LogMessage += AppendLog;
        _voiceService.InputLevelChanged += OnVoiceInputLevelChanged;
        _killSwitch.Triggered += OnKillSwitchTriggered;
        _killSwitch.PushToTalkPressed += OnGlobalPushToTalkPressed;
        _killSwitch.PushToTalkReleased += OnGlobalPushToTalkReleased;

        _trayIcon.IsWindowVisibleProvider = () => IsVisible && WindowState != WindowState.Minimized;
        _trayIcon.IsDryRunEnabledProvider = () => DryRunCheckBox.IsChecked == true;
        _trayIcon.ToggleWindowRequested += ToggleAmbientVisibility;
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
            _agentController.LogMessage -= AppendLog;
            _agentController.StateChanged -= OnAgentStateChanged;
        }

        _agentController = controller;
        _agentController.LogMessage += AppendLog;
        _agentController.StateChanged += OnAgentStateChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Keep MainWindow visible to user screenshot tools (Win+Shift+S) while idle;
        // exclude from screen captures automatically while an agent run is executing.
        SetCaptureExclusion(exclude: false);
        _trayIcon.Attach(_hwnd, $"Navigator · Hold {_settings.PushToTalkHotkey} to talk");
        if (!_trayIcon.RegisterToggleHotkey(_settings.ToggleWindowHotkey))
        {
            AppendLog($"Note: Toggle hotkey '{_settings.ToggleWindowHotkey}' is already in use by another app; use the tray icon to show/hide.");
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
        AppendLog($"Navigator ready · Model: {_settings.Model} · MaxTurns: {_settings.MaxTurns}");
        AppendLog($"Voice: {_voiceService.HardwareSummary}");
        if (!hasKey)
        {
            AppendLog("Warning: ANTHROPIC_API_KEY is not set in environment variables.");
        }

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
        double targetWidth = Math.Clamp(Math.Round(workArea.Width * 0.62), MinWidth, Math.Max(MinWidth, Math.Min(920, workArea.Width - 32)));
        double targetHeight = Math.Clamp(340, MinHeight, Math.Max(MinHeight, workArea.Height - 48));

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

            _expandedHeight = Math.Max(MinHeight, ActualHeight > CompactWindowHeight + 40 ? ActualHeight : 340);
            OptionsPanel.Visibility = Visibility.Collapsed;
            ActionLogBorder.Visibility = Visibility.Collapsed;
            MinHeight = CompactWindowHeight;
            Height = CompactWindowHeight;
            CompactToggleButton.Content = "▾";
            CompactToggleButton.ToolTip = "Expand full console";
        }
        else
        {
            OptionsPanel.Visibility = Visibility.Visible;
            ActionLogBorder.Visibility = Visibility.Visible;
            MinHeight = 240;
            Height = Math.Max(240, _expandedHeight);
            CompactToggleButton.Content = "▴";
            CompactToggleButton.ToolTip = "Toggle compact Spotlight bar";
        }
    }

    public void HideToTray(bool showToast = false)
    {
        Hide();
        if (showToast)
        {
            _overlayWindow.ShowToast(
                "Ambient Mode",
                $"Hold {_settings.PushToTalkHotkey} to speak · {_settings.ToggleWindowHotkey} to show bar",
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
            _killSwitch.TriggerManual("Stopped by user");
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

        // Second click while in hands-free toggle mode stops recording and transcribes.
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
                // Quick click switches seamlessly to hands-free toggle mode so short taps never fail.
                _isVoiceToggleMode = true;
                AppendLog("Hands-free listening active — click Mic again to finish.");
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
        if (_runCts is not null || _isVoiceListening || _isVoiceTranscribing)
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
            AppendLog($"Microphone error: {ex.Message}");
            return;
        }

        _isVoiceListening = true;
        _activePttSource = source;

        var usage = _agentController?.SessionUsage ?? TokenUsageSnapshot.Zero;
        bool dryRun = DryRunCheckBox.IsChecked == true;
        _overlayWindow.UpdateStatus(AgentRunState.Listening, usage.EstimatedCostUsd, dryRun);
        UpdateHeaderState(AgentRunState.Listening, usage, dryRun);
        UpdateMicButtonVisual();
        AppendLog(source == "hotkey"
            ? $"Listening ({_settings.PushToTalkHotkey} held)..."
            : "Listening (Mic button held)...");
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
        UpdateHeaderState(AgentRunState.Transcribing, usage, dryRun);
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
            UpdateHeaderState(AgentRunState.Stopped, usage, dryRun);
            AppendLog("Voice transcription cancelled.");
            return;
        }

        if (failure is not null)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, usage, dryRun);
            AppendLog($"Voice transcription failed: {failure.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(transcript))
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, usage, dryRun);
            AppendLog("No speech detected.");
            return;
        }

        InstructionTextBox.Text = transcript;
        AppendLog($"Voice transcript: \"{transcript}\"");

        if (ConfirmVoiceCheckBox.IsChecked == true)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, usage, dryRun);
            InstructionTextBox.Focus();
            InstructionTextBox.CaretIndex = InstructionTextBox.Text.Length;
            AppendLog("Review Voice enabled — edit if needed, then press Enter or Start.");
            return;
        }

        await StartAgentRunAsync();
    }

    private void TestOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int cx = bounds.Left + bounds.Width / 2;
        int cy = bounds.Top + bounds.Height / 2;
        bool dryRun = DryRunCheckBox.IsChecked == true;

        _overlayWindow.ShowTargetHighlight(
            cx,
            cy,
            dryRun ? "Dry Run Target Preview" : "Click-Through Preview",
            dryRun ? OverlayAccent.DryRun : OverlayAccent.Click,
            durationMs: 1400);

        _overlayWindow.ShowBoundingBox(
            cx - 120,
            cy - 70,
            240,
            140,
            "Sample Overlay Region",
            OverlayAccent.Annotation,
            durationMs: 1500);

        AppendLog($"Rendered click-through preview at physical ({cx}, {cy}).");
    }

    private async void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ActionLogTextBox.Text ?? string.Empty);
            CopyLogButton.Content = "Copied!";
            await Task.Delay(1200);
            CopyLogButton.Content = "Copy Log";
        }
        catch (Exception ex)
        {
            AppendLog($"Clipboard copy failed: {ex.Message}");
        }
    }

    private async Task StartAgentRunAsync()
    {
        string instruction = InstructionTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(instruction))
        {
            AppendLog("Enter an instruction first.");
            InstructionTextBox.Focus();
            return;
        }

        if (_agentController is null)
        {
            AppendLog("Agent controller is not wired up yet.");
            return;
        }

        bool dryRun = DryRunCheckBox.IsChecked == true;
        IntPtr targetHwnd = _lastExternalForegroundWindow;

        _runCts = new CancellationTokenSource();
        _killSwitch.AttachCancellationSource(_runCts);
        SetRunningUiState(true);

        // Hide MainWindow from DWM screen capture for the duration of the run so Claude never sees our UI,
        // and wait two DWM frames (~35ms) before the first screenshot.
        SetCaptureExclusion(exclude: true);

        // Return focus to the last active external application so keyboard actions target it cleanly.
        if (!dryRun && targetHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(targetHwnd))
        {
            NativeMethods.SetForegroundWindow(targetHwnd);
        }

        await Task.Delay(40);

        try
        {
            await _agentController.RunAsync(instruction, dryRun, targetHwnd, _runCts.Token);
        }
        catch (OperationCanceledException)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, _agentController.SessionUsage, dryRun);
            AppendLog("Run halted.");
        }
        catch (Exception ex)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, _agentController.SessionUsage, dryRun);
            AppendLog($"Error: {ex.Message}");
        }
        finally
        {
            // Restore normal display affinity when idle/stopped so Snipping Tool can capture MainWindow.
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
            UpdateHeaderState(AgentRunState.Stopped, _agentController.SessionUsage, dryRun);
            AppendLog("Run halted.");
        }
        catch (Exception ex)
        {
            _overlayWindow.ClearAnnotations();
            double cost = _agentController.SessionUsage.EstimatedCostUsd;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, _agentController.SessionUsage, dryRun);
            AppendLog($"Error: {ex.Message}");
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
            double cost = _agentController?.SessionUsage.EstimatedCostUsd ?? 0.0;
            bool dryRun = DryRunCheckBox.IsChecked == true;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, cost, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, _agentController?.SessionUsage ?? TokenUsageSnapshot.Zero, dryRun);
            AppendLog($"[KILL SWITCH] {reason} — halted input and cleared overlay.");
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
        UpdateHeaderState(state, usage, dryRun);
    }

    private void UpdateHeaderState(AgentRunState state, TokenUsageSnapshot usage, bool dryRun)
    {
        HeaderStateLabel.Text = dryRun && state is not (AgentRunState.Idle or AgentRunState.Stopped or AgentRunState.Listening or AgentRunState.Transcribing)
            ? $"{state} (Dry)"
            : state.ToString();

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
            _ => Color.FromRgb(0x64, 0x74, 0x8B)
        };
        HeaderStatusDot.Fill = new SolidColorBrush(dot);

        long cached = usage.CacheReadInputTokens;
        long totalIn = usage.InputTokens + usage.CacheCreationInputTokens + usage.CacheReadInputTokens;
        TokenCostText.Text =
            $"In {FormatTokens(totalIn)} ({FormatTokens(cached)} cached) · Out {FormatTokens(usage.OutputTokens)} · ${usage.EstimatedCostUsd:F4}";
    }

    private static string FormatTokens(long count) =>
        count >= 10_000 ? $"{count / 1000.0:F1}k" : count.ToString();

    private void SetRunningUiState(bool running)
    {
        InstructionTextBox.IsEnabled = !running;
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
            StartStopButton.Content = "Start";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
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
            MicButton.Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            MicButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
            MicIconPath.Fill = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        }
    }

    public void AppendLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => AppendLog(message));
            return;
        }

        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _logEntries.Add(line);

        while (_logEntries.Count > 300)
        {
            _logEntries.RemoveAt(0);
        }

        ActionLogTextBox.Text = string.Join(Environment.NewLine, _logEntries);
        if (ActionLogTextBox.SelectionLength == 0)
        {
            ActionLogTextBox.CaretIndex = ActionLogTextBox.Text.Length;
            ActionLogTextBox.ScrollToEnd();
        }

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

        FrameworkElement[] buttons = [MinimizeButton, MaximizeRestoreButton, CloseButton];
        foreach (var btn in buttons)
        {
            if (btn.ActualWidth < 20 || btn.ActualHeight < 18)
            {
                return false;
            }

            Rect rect = btn.TransformToAncestor(this).TransformBounds(new Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
            if (rect.Left < 0 || rect.Top < 0 || rect.Right > ActualWidth + 0.5 || rect.Bottom > ActualHeight + 0.5)
            {
                return false;
            }
        }

        return true;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _foregroundTracker.Stop();
        _voiceService.LogMessage -= AppendLog;
        _voiceService.InputLevelChanged -= OnVoiceInputLevelChanged;
        _voiceService.CancelRecording();
        _voiceCts?.Cancel();
        _voiceCts?.Dispose();
        _voiceCts = null;
        if (_ownsVoiceService)
        {
            _voiceService.Dispose();
        }

        _killSwitch.PushToTalkPressed -= OnGlobalPushToTalkPressed;
        _killSwitch.PushToTalkReleased -= OnGlobalPushToTalkReleased;
        _killSwitch.TriggerManual("Window closed");
        _killSwitch.Dispose();
        _trayIcon.Dispose();
        _overlayWindow.Close();
    }
}
