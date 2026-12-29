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
    private AppSettings _settings;
    private readonly UserSettingsStore? _settingsStore;
    private readonly IUsageLedger? _usageLedger;
    private readonly SpendLimitTracker? _spendTracker;
    private readonly IScreenCaptureService? _screenCapture;
    private readonly IUiAutomationService? _uiAutomation;
    private readonly IArtifactPresenter? _artifactPresenter;
    private readonly IScreenWatcherService? _screenWatcher;
    private readonly IRoutineService? _routineService;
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
    private SettingsWindow? _settingsWindow;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _voiceCts;
    private SelectedScreenRegion? _pendingRegion;
    private Task<CursorPointContext?>? _pendingCursorContextTask;
    private SavedRoutine? _pendingVoiceRoutine;
    private UserActionHandoff? _pendingUserAction;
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
    private string _effectiveToggleHotkey;

    public MainWindow()
        : this(AppSettings.Load(), null, null, null, null, null, null, null, null)
    {
    }

    public MainWindow(
        AppSettings settings,
        IAgentController? agentController,
        VoiceService? voiceService = null,
        IScreenCaptureService? screenCapture = null,
        IArtifactPresenter? artifactPresenter = null,
        WindowAnchorTracker? sharedAnchorTracker = null,
        IUiAutomationService? uiAutomation = null,
        IScreenWatcherService? screenWatcher = null,
        IRoutineService? routineService = null,
        UserSettingsStore? settingsStore = null,
        IUsageLedger? usageLedger = null,
        SpendLimitTracker? spendTracker = null)
    {
        InitializeComponent();

        _settingsStore = settingsStore;
        _usageLedger = usageLedger;
        _spendTracker = spendTracker;
        _settings = settingsStore?.Current ?? settings;
        _screenCapture = screenCapture;
        _uiAutomation = uiAutomation;
        _artifactPresenter = artifactPresenter;
        _screenWatcher = screenWatcher;
        _routineService = routineService;
        _overlayWindow = new OverlayWindow(sharedAnchorTracker);
        _dismissBar = new AnnotationDismissBar();
        _killSwitch = new KillSwitchService(_settings.PushToTalkHotkey, _settings.ClearAnnotationsHotkey);
        _killSwitch.SetSkipClearAnnotationsWindowPredicate(hwnd =>
            _artifactPresenter?.IsArtifactWindowHandle(hwnd) == true);
        _trayIcon = new TrayIconService();
        _ownsVoiceService = voiceService is null;
        _voiceService = voiceService ?? new VoiceService(_settings.WhisperModel);
        _logFilePath = ResolveSessionLogFilePath();

        _effectiveToggleHotkey = _settings.ToggleWindowHotkey;
        ConfirmVoiceCheckBox.IsChecked = _settings.ConfirmVoiceBeforeSend;
        UpdateHotkeyHintsAndTooltips();

        if (_settingsStore is not null)
        {
            _settingsStore.SettingsChanged += OnUserSettingsChanged;
        }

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
        _killSwitch.ScrollKeyPressed += OnScrollKeyPressed;

        _overlayWindow.PersistentAnnotationCountChanged += _ => RefreshPinnedOverlayUi();
        if (_artifactPresenter is not null)
        {
            _artifactPresenter.ActiveArtifactCountChanged += _ => RefreshPinnedOverlayUi();
        }
        if (_screenWatcher is not null)
        {
            _screenWatcher.ActiveWatcherCountChanged += _ => Dispatcher.InvokeAsync(() =>
                UpdateInfoPopover(_agentController?.SessionUsage ?? TokenUsageSnapshot.Zero));
            _screenWatcher.WatcherTriggered += OnScreenWatcherTriggered;
            _screenWatcher.WatcherSpendLimitPaused += (title, message) => Dispatcher.InvokeAsync(() =>
            {
                AppendActivity(message);
                _overlayWindow.ShowToast("Watcher paused", message, OverlayAccent.DryRun, durationMs: 6000);
            });
            _screenWatcher.WatcherUsageRecorded += evt =>
                _agentController?.RecordExternalUsage(
                    evt.InputTokens,
                    evt.OutputTokens,
                    evt.Estimate.EffectiveCostUsd,
                    evt.CacheWriteTokens,
                    evt.CacheReadTokens,
                    evt.Estimate.IsPriceKnown,
                    evt.Estimate.KnownCostUsd,
                    recordInSpendTracker: false);
        }
        _dismissBar.ClearRequested += OnClearAnnotationsRequested;

        _trayIcon.IsWindowVisibleProvider = () => IsVisible && WindowState != WindowState.Minimized;
        _trayIcon.IsDryRunEnabledProvider = () => DryRunCheckBox.IsChecked == true;
        _trayIcon.PinnedCountProvider = () => GetTotalPinnedOverlayCount();
        _trayIcon.ActiveWatcherCountProvider = () => _screenWatcher?.ActiveWatcherCount ?? 0;
        _trayIcon.RoutinesProvider = () => _routineService?.ListRoutines() ?? Array.Empty<SavedRoutine>();
        _trayIcon.ToggleWindowRequested += ToggleAmbientVisibility;
        _trayIcon.RegionSelectRequested += () => _ = BeginRegionSelectionAsync();
        _trayIcon.ClearPinsRequested += OnClearAnnotationsRequested;
        _trayIcon.StopWatchersRequested += OnStopWatchersRequested;
        _trayIcon.RoutineRunRequested += routine => Dispatcher.InvokeAsync(() => _ = LaunchSavedRoutineAsync(routine));
        _trayIcon.ToggleDryRunRequested += () => DryRunCheckBox.IsChecked = !(DryRunCheckBox.IsChecked == true);
        _trayIcon.SettingsRequested += OpenSettingsWindow;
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
            _agentController.UsageChanged -= OnExternalUsageChanged;
            _agentController.UserActionNeeded -= OnUserActionNeeded;
        }

        _agentController = controller;
        _agentController.LogMessage += WriteDiagnosticLog;
        _agentController.ActivityMessage += AppendActivity;
        _agentController.StateChanged += OnAgentStateChanged;
        _agentController.UsageChanged += OnExternalUsageChanged;
        _agentController.UserActionNeeded += OnUserActionNeeded;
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

        RegisterSystemHotkeys(notifyUserOnConflict: false);

        PositionFloatingBar();
    }

    private void RegisterSystemHotkeys(bool notifyUserOnConflict)
    {
        // Unregister both first so swapping Toggle and Region shortcuts in one save never collides with itself.
        _trayIcon.UnregisterSystemHotkeys();

        string? registeredToggle = null;
        foreach (string candidate in TrayIconService.GetToggleHotkeyCandidates(_settings.ToggleWindowHotkey))
        {
            if (_trayIcon.RegisterToggleHotkey(candidate))
            {
                registeredToggle = candidate;
                break;
            }
        }

        if (registeredToggle is null)
        {
            _effectiveToggleHotkey = string.Empty;
            WriteDiagnosticLog($"Toggle hotkey '{_settings.ToggleWindowHotkey}' and fallbacks unavailable; tray icon remains active.");
            if (notifyUserOnConflict)
            {
                AppendActivity($"Shortcut '{_settings.ToggleWindowHotkey}' is already in use by another app; use the tray icon to reopen Navigator.");
            }
        }
        else if (!registeredToggle.Equals(_settings.ToggleWindowHotkey, StringComparison.OrdinalIgnoreCase))
        {
            _effectiveToggleHotkey = registeredToggle;
            WriteDiagnosticLog($"Toggle hotkey '{_settings.ToggleWindowHotkey}' unavailable; fell back to '{_effectiveToggleHotkey}'.");
            if (notifyUserOnConflict)
            {
                AppendActivity($"Shortcut '{_settings.ToggleWindowHotkey}' is in use by another app; using '{_effectiveToggleHotkey}' instead.");
            }
        }
        else
        {
            _effectiveToggleHotkey = registeredToggle;
        }

        if (!_trayIcon.RegisterRegionSelectHotkey(_settings.RegionSelectHotkey))
        {
            WriteDiagnosticLog($"Region select hotkey '{_settings.RegionSelectHotkey}' unavailable.");
            if (notifyUserOnConflict)
            {
                AppendActivity($"Select-area shortcut '{_settings.RegionSelectHotkey}' is already in use by another app.");
            }
        }

        UpdateHotkeyHintsAndTooltips();
    }

    private void UpdateHotkeyHintsAndTooltips()
    {
        string pttDisplay = UserFacingFormatter.FormatHotkeyForDisplay(_settings.PushToTalkHotkey);
        MicButton.ToolTip = $"Click to toggle, or hold {pttDisplay} to speak";
        SelectAreaButton.ToolTip = $"Select an area on screen ({_settings.RegionSelectHotkey})";
        AmbientHideButton.ToolTip = string.IsNullOrWhiteSpace(_effectiveToggleHotkey)
            ? "Hide to tray (click tray icon to reopen)"
            : $"Hide to tray ({_effectiveToggleHotkey} to reopen)";
        ClearPinsButton.ToolTip = $"Remove pinned highlights ({_settings.ClearAnnotationsHotkey})";
        ShortcutHintText.Text = $"Hold {pttDisplay} to speak · {_settings.RegionSelectHotkey} to select area · Esc×2 to stop";
        _trayIcon.UpdateTooltip($"Navigator · Hold {pttDisplay} to speak");

        int pins = _overlayWindow.PersistentAnnotationCount;
        int widgets = _artifactPresenter?.ActiveArtifactCount ?? 0;
        if (pins + widgets > 0)
        {
            _dismissBar.UpdateCounts(pins, widgets, _settings.ClearAnnotationsHotkey);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsWindow();
    }

    public void OpenSettingsWindow()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(OpenSettingsWindow);
            return;
        }

        if (_settingsWindow is { IsLoaded: true })
        {
            if (!_settingsWindow.IsVisible)
            {
                _settingsWindow.Show();
            }

            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            _settingsWindow.Activate();
            return;
        }

        if (_settingsStore is not null && _runCts is null)
        {
            AppSettings reloaded = _settingsStore.ReloadFromDisk();
            ApplyRuntimeHotkeysFromSettings(reloaded, notifyUserOnConflict: false);
        }

        double? todaySpend = _spendTracker?.DailySpendUsd;
        var win = new SettingsWindow(
            _settingsStore,
            _settings,
            ledgerFilePath: _usageLedger?.FilePath,
            todayUtcSpendUsd: todaySpend,
            excludeFromCapture: _runCts is not null);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, win))
            {
                _settingsWindow = null;
            }
        };

        _settingsWindow = win;
        win.Show();
        win.Activate();
    }

    private void ApplyRuntimeHotkeysFromSettings(AppSettings updated, bool notifyUserOnConflict)
    {
        AppSettings previous = _settings;
        _settings = updated.Clone();

        _killSwitch.SetPushToTalkHotkey(_settings.PushToTalkHotkey);
        _killSwitch.SetClearAnnotationsHotkey(_settings.ClearAnnotationsHotkey);

        bool systemHotkeyChanged =
            !string.Equals(previous.ToggleWindowHotkey, _settings.ToggleWindowHotkey, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(previous.RegionSelectHotkey, _settings.RegionSelectHotkey, StringComparison.OrdinalIgnoreCase);
        if (systemHotkeyChanged && _hwnd != IntPtr.Zero)
        {
            RegisterSystemHotkeys(notifyUserOnConflict);
        }
        else
        {
            UpdateHotkeyHintsAndTooltips();
        }
    }

    private void OnUserSettingsChanged(AppSettings updated)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnUserSettingsChanged(updated));
            return;
        }

        string previousModel = _settings.Model;
        ApplyRuntimeHotkeysFromSettings(updated, notifyUserOnConflict: true);

        bool modelChanged = !string.Equals(previousModel, _settings.Model, StringComparison.OrdinalIgnoreCase);
        WriteDiagnosticLog(
            $"Settings saved · Model: {_settings.Model} · Effort: {_settings.Effort} · MaxTurns: {_settings.MaxTurns} " +
            $"· Limits: ${_settings.MaxCostUsd:F2}/${_settings.MaxSessionCostUsd:F2}/${_settings.MaxDailyCostUsd:F2}");
        if (modelChanged && _agentController?.HasActiveThread == true)
        {
            AppendActivity($"Saved settings — {ModelPricing.FormatPlainName(_settings.Model)} will be used for your next new conversation.");
        }
        else
        {
            AppendActivity("Saved settings — changes apply on your next request.");
        }
    }

    private bool HideSettingsWindowForRun()
    {
        if (_settingsWindow is { IsLoaded: true, IsVisible: true })
        {
            _settingsWindow.Hide();
            return true;
        }

        return false;
    }

    private void RestoreSettingsWindowAfterRun()
    {
        if (_settingsWindow is { IsLoaded: true, IsVisible: false })
        {
            bool prevShowActivated = _settingsWindow.ShowActivated;
            _settingsWindow.ShowActivated = false;
            try
            {
                _settingsWindow.Show();
            }
            finally
            {
                _settingsWindow.ShowActivated = prevShowActivated;
            }
        }
    }

    public bool SetCaptureExclusion(bool exclude)
    {
        _settingsWindow?.SetCaptureExclusion(exclude);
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
        if (pid == 0 || pid == (uint)Environment.ProcessId || !NativeMethods.IsWindowVisible(fg))
        {
            return;
        }

        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            if (AgentController.IsTransientWindowsShellProcess(proc.ProcessName))
            {
                return;
            }
        }
        catch
        {
            // Ignore exited/inaccessible processes.
        }

        _lastExternalForegroundWindow = fg;
    }

    private int GetTotalPinnedOverlayCount() =>
        _overlayWindow.PersistentAnnotationCount + (_artifactPresenter?.ActiveArtifactCount ?? 0);

    private void RefreshPinnedOverlayUi()
    {
        Dispatcher.InvokeAsync(() =>
        {
            int pins = _overlayWindow.PersistentAnnotationCount;
            int widgets = _artifactPresenter?.ActiveArtifactCount ?? 0;
            int total = pins + widgets;

            _killSwitch.SetPinnedAnnotationsActive(total > 0);
            _dismissBar.UpdateCounts(pins, widgets, _settings.ClearAnnotationsHotkey);
            ClearPinsButton.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearPinsButton.Content = (pins, widgets) switch
            {
                (> 0, > 0) => $"Clear {total} overlays",
                (0, 1) => "Close interactive view",
                (0, > 1) => $"Close {widgets} views",
                (1, 0) => "Clear 1 highlight",
                _ => $"Clear {pins} highlights"
            };
            UpdateInfoPopover(_agentController?.SessionUsage ?? TokenUsageSnapshot.Zero);
        });
    }

    private void OnScrollKeyPressed(int vkCode, bool altDown)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return;
        }

        IntPtr fgRoot = NativeMethods.GetRootWindow(fg);
        if (fgRoot != IntPtr.Zero)
        {
            _overlayWindow.NotifyForegroundScrollKey(fgRoot, vkCode, altDown);
        }
    }

    private void OnClearAnnotationsRequested()
    {
        Dispatcher.InvokeAsync(() =>
        {
            int pins = _overlayWindow.PersistentAnnotationCount;
            int widgets = _artifactPresenter?.ActiveArtifactCount ?? 0;
            if (pins > 0)
            {
                _overlayWindow.ClearPersistentAnnotations();
            }

            if (widgets > 0)
            {
                _artifactPresenter?.CloseArtifacts();
            }

            if (pins > 0 || widgets > 0)
            {
                AppendActivity(widgets > 0 && pins == 0 ? "Closed interactive view." : "Cleared onscreen overlays.");
            }
        });
    }

    private void OnStopWatchersRequested()
    {
        Dispatcher.InvokeAsync(() =>
        {
            int stopped = _screenWatcher?.StopWatchers() ?? 0;
            if (stopped > 0)
            {
                AppendActivity(stopped == 1 ? "Stopped background screen watcher." : $"Stopped {stopped} screen watchers.");
            }
        });
    }

    private void OnScreenWatcherTriggered(ScreenWatcherTriggerEvent evt)
    {
        Dispatcher.InvokeAsync(() =>
        {
            string costNote = evt.IsPriceKnown
                ? $"cost=${evt.CostUsd:F5}"
                : $"{CostEstimate.PriceUnknownText}; limit=${evt.CostUsd:F5}";
            WriteDiagnosticLog($"[WATCHER {evt.WatcherId}] {evt.Summary} ({costNote})");
            AppendActivity(evt.Summary);
            _overlayWindow.ShowToast(
                evt.Expired || evt.WindowClosed ? "Watcher Stopped" : evt.Title,
                evt.Summary,
                evt.Expired || evt.WindowClosed ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                durationMs: 6000);
            UpdateInfoPopover(_agentController?.SessionUsage ?? TokenUsageSnapshot.Zero);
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
            string reopenHint = string.IsNullOrWhiteSpace(_effectiveToggleHotkey)
                ? "click tray icon to reopen"
                : $"{_effectiveToggleHotkey} to reopen";
            _overlayWindow.ShowToast(
                "Running in background",
                $"Hold {pttDisplay} to speak · {reopenHint}",
                OverlayAccent.Annotation,
                durationMs: 3200);
        }
    }

    public void RestoreAndActivateFromSecondInstance()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(RestoreAndActivateFromSecondInstance);
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        InstructionTextBox.Focus();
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
        bool isEmpty = string.IsNullOrEmpty(InstructionTextBox.Text);
        PlaceholderText.Visibility = isEmpty
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateClearPromptButtonVisibility();
    }

    private void ClearPromptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts is not null)
        {
            return;
        }

        InstructionTextBox.Text = string.Empty;
        InstructionTextBox.Focus();
    }

    private void UpdateClearPromptButtonVisibility()
    {
        ClearPromptButton.Visibility = _runCts is null && !string.IsNullOrEmpty(InstructionTextBox.Text)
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
        else if (e.Key == Key.Escape
                 && _runCts is null
                 && !_isVoiceListening
                 && !_isVoiceTranscribing
                 && !string.IsNullOrEmpty(InstructionTextBox.Text))
        {
            e.Handled = true;
            InstructionTextBox.Text = string.Empty;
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

    private void NewThreadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts is not null)
        {
            return;
        }

        ClearPendingUserAction(clearHighlight: true, notifyController: true);
        _agentController?.ResetThread("user clicked New Thread");
        _pendingCursorContextTask = null;
        NewThreadButton.Visibility = Visibility.Collapsed;
        ContinueButton.Visibility = Visibility.Collapsed;
        _activityEntries.Clear();
        AppendActivity("Started a new conversation.");
        InstructionTextBox.Focus();
    }

    private void DryRunCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _runCts is not null)
        {
            return;
        }

        if (_agentController?.HasActiveThread == true)
        {
            _agentController.ResetThread("Preview Only toggled");
            NewThreadButton.Visibility = Visibility.Collapsed;
            ContinueButton.Visibility = Visibility.Collapsed;
        }
    }

    private void BeginPushToTalk(string source)
    {
        if (_runCts is not null || _isVoiceListening || _isVoiceTranscribing || _isRegionSelecting)
        {
            return;
        }

        // Capture Point & Ask cursor coordinates and underlying external window at the exact moment PTT begins.
        _pendingCursorContextTask = CaptureCursorPointContextAsync();

        try
        {
            if (!_voiceService.StartRecording())
            {
                _pendingCursorContextTask = null;
                return;
            }
        }
        catch (Exception ex)
        {
            _pendingCursorContextTask = null;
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

    private Task<CursorPointContext?> CaptureCursorPointContextAsync()
    {
        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return Task.FromResult<CursorPointContext?>(null);
        }

        IntPtr hit = NativeMethods.WindowFromPoint(pt);
        if (hit == IntPtr.Zero)
        {
            return Task.FromResult<CursorPointContext?>(null);
        }

        IntPtr root = NativeMethods.GetRootWindow(hit);
        if (root == IntPtr.Zero || !NativeMethods.IsWindowVisible(root))
        {
            return Task.FromResult<CursorPointContext?>(null);
        }

        NativeMethods.GetWindowThreadProcessId(root, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return Task.FromResult<CursorPointContext?>(null);
        }

        string winTitle = NativeMethods.GetWindowTitle(root);
        string procName = string.Empty;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch
        {
            // Best-effort process name lookup.
        }

        int px = pt.X;
        int py = pt.Y;
        DateTimeOffset capturedAtUtc = DateTimeOffset.UtcNow;
        var uia = _uiAutomation;

        return Task.Run(async () =>
        {
            PointHitTestSummary? hitSummary = null;
            if (uia is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(220));
                    hitSummary = await uia.HitTestPhysicalPointAsync(px, py, cts.Token);
                }
                catch
                {
                    // Non-fatal: crop + cursor coordinates are still captured.
                }
            }

            return (CursorPointContext?)new CursorPointContext(px, py, root, winTitle, procName, hitSummary, capturedAtUtc);
        });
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
            _pendingCursorContextTask = null;
            _overlayWindow.UpdateStatus(AgentRunState.Stopped, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Stopped, dryRun);
            AppendActivity("Listening cancelled.");
            return;
        }

        if (failure is not null)
        {
            _pendingCursorContextTask = null;
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            WriteDiagnosticLog($"Voice transcription failed: {failure.Message}");
            AppendActivity("Couldn't transcribe that recording — please try again.");
            return;
        }

        if (string.IsNullOrWhiteSpace(transcript))
        {
            _pendingCursorContextTask = null;
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            AppendActivity("Didn't hear any speech — try speaking a little closer to the mic.");
            return;
        }

        InstructionTextBox.Text = transcript;
        WriteDiagnosticLog($"Voice transcript: \"{transcript}\"");
        AppendActivity($"Heard: \"{transcript}\"");

        // Speech-misfire protection: when voice matches a saved routine, require explicit confirmation before launching.
        var matchedRoutine = _routineService?.TryMatchVoiceTrigger(transcript);
        if (matchedRoutine is not null)
        {
            _pendingCursorContextTask = null;
            _pendingVoiceRoutine = matchedRoutine;
            RoutineConfirmText.Text = $"Run saved routine \"{matchedRoutine.Name}\"?";
            RoutineConfirmBanner.Visibility = Visibility.Visible;
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            _overlayWindow.ShowToast(
                "Confirm Routine",
                $"Voice matched \"{matchedRoutine.Name}\" — click Run in Navigator to start.",
                OverlayAccent.Annotation,
                durationMs: 5500);
            AppendActivity($"Matched routine \"{matchedRoutine.Name}\" — click Run to start or Cancel.");
            return;
        }

        if (ConfirmVoiceCheckBox.IsChecked == true)
        {
            _overlayWindow.UpdateStatus(AgentRunState.Idle, usage.EstimatedCostUsd, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
            InstructionTextBox.Focus();
            InstructionTextBox.CaretIndex = InstructionTextBox.Text.Length;
            AppendActivity("Edit if needed, then press Enter or click Go.");
            return;
        }

        await StartAgentRunAsync(fromVoice: true);
    }

    public Task<RoutineDraft?> ShowRoutineEditorAsync(RoutineDraft draft, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<RoutineDraft?>(ct);
        }

        return Dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                return (RoutineDraft?)null;
            }

            var dlg = new RoutineEditorWindow(draft);
            using var reg = ct.Register(() => Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (dlg.IsLoaded)
                    {
                        dlg.DialogResult = false;
                    }
                }
                catch
                {
                    // Ignore if already closed.
                }
            }));

            bool? ok = dlg.ShowDialog();
            return !ct.IsCancellationRequested && ok == true ? dlg.ApprovedDraft : null;
        }).Task;
    }

    private void ConfirmRunRoutineButton_Click(object sender, RoutedEventArgs e)
    {
        var routine = _pendingVoiceRoutine;
        ClearPendingVoiceRoutine();
        if (routine is not null && _runCts is null)
        {
            _ = LaunchSavedRoutineAsync(routine);
        }
    }

    private void CancelRunRoutineButton_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingVoiceRoutine();
        AppendActivity("Cancelled routine.");
    }

    private void ClearPendingVoiceRoutine()
    {
        _pendingVoiceRoutine = null;
        RoutineConfirmBanner.Visibility = Visibility.Collapsed;
    }

    private void OnUserActionNeeded(UserActionHandoff handoff)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnUserActionNeeded(handoff));
            return;
        }

        ClearPendingVoiceRoutine();
        _pendingUserAction = handoff;
        UserActionBannerHeading.Text = UserActionHandoff.FormatBannerHeading(
            handoff.TargetAppName,
            handoff.TargetWindowTitle);
        UserActionBannerText.Text = string.IsNullOrWhiteSpace(handoff.Message)
            ? "Check the page before entering details, then click Done — Continue."
            : $"Assistant note: {handoff.Message.Trim()}";
        UserActionBanner.Visibility = Visibility.Visible;

        if (_isCompactMode)
        {
            SetCompactMode(false);
        }

        // Bring Navigator into view without activating it so keyboard focus stays in the target app (never in InstructionTextBox).
        if (!IsVisible)
        {
            bool prevShowActivated = ShowActivated;
            ShowActivated = false;
            try
            {
                Show();
            }
            finally
            {
                ShowActivated = prevShowActivated;
            }
        }

        if (_hwnd != IntPtr.Zero && (WindowState == WindowState.Minimized || NativeMethods.IsIconic(_hwnd)))
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }

        try
        {
            System.Media.SystemSounds.Asterisk.Play();
        }
        catch
        {
            // Ignore audio device errors.
        }
    }

    private void ClearPendingUserAction(bool clearHighlight = true, bool notifyController = false)
    {
        if (clearHighlight && !string.IsNullOrWhiteSpace(_pendingUserAction?.HighlightAnnotationId))
        {
            _overlayWindow.RemovePersistentAnnotation(_pendingUserAction.HighlightAnnotationId);
        }

        _pendingUserAction = null;
        UserActionBanner.Visibility = Visibility.Collapsed;
        if (notifyController)
        {
            _agentController?.ClearPendingUserAction();
        }
    }

    private void UserActionContinueButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts is not null)
        {
            return;
        }

        string continueInstruction = UserActionHandoff.BuildContinueInstruction(_pendingUserAction?.OriginalInstruction);
        ClearPendingUserAction(clearHighlight: true, notifyController: false);
        _ = StartAgentRunAsync(
            fromVoice: false,
            overrideInstruction: continueInstruction,
            isHandoffContinue: true);
    }

    private void UserActionDismissButton_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingUserAction(clearHighlight: true, notifyController: true);
        if (_runCts is null)
        {
            double cost = _agentController?.SessionUsage.EstimatedCostUsd ?? 0.0;
            bool dryRun = DryRunCheckBox.IsChecked == true;
            _overlayWindow.UpdateStatus(AgentRunState.Idle, cost, dryRun);
            UpdateHeaderState(AgentRunState.Idle, dryRun);
        }
    }

    private async Task LaunchSavedRoutineAsync(SavedRoutine routine)
    {
        if (_runCts is not null || _routineService is null)
        {
            return;
        }

        _routineService.MarkRoutineRun(routine.Id);
        InstructionTextBox.Text = _routineService.BuildExecutionInstruction(routine);
        _agentController?.ResetThread($"starting routine '{routine.Name}'");
        AppendActivity($"Running routine \"{routine.Name}\"...");
        await StartAgentRunAsync(fromVoice: false);
    }

    private async Task StartAgentRunAsync(
        bool fromVoice = false,
        string? overrideInstruction = null,
        bool isHandoffContinue = false)
    {
        ClearPendingVoiceRoutine();
        ClearPendingUserAction(clearHighlight: true, notifyController: !isHandoffContinue);
        string instruction = string.IsNullOrWhiteSpace(overrideInstruction)
            ? InstructionTextBox.Text.Trim()
            : overrideInstruction.Trim();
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

        CursorPointContext? cursorContext = null;
        var cursorTask = _pendingCursorContextTask;
        _pendingCursorContextTask = null;
        if (cursorTask is not null)
        {
            try
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                var candidate = await cursorTask.WaitAsync(waitCts.Token);
                if (candidate is not null && !candidate.IsExpired(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(90)))
                {
                    cursorContext = candidate;
                }
            }
            catch
            {
                // Non-fatal: proceed without Point & Ask crop if hit-test timed out.
            }
        }

        bool dryRun = DryRunCheckBox.IsChecked == true;
        IntPtr targetHwnd = _lastExternalForegroundWindow;
        SelectedScreenRegion? region = _pendingRegion;
        ClearPendingRegion();

        _runCts = new CancellationTokenSource();
        _killSwitch.AttachCancellationSource(_runCts);
        SetRunningUiState(true);

        // Hide MainWindow from DWM screen capture for the duration of the run,
        // and hide any open Settings window so it doesn't sit invisibly over the app underneath.
        bool hidSettingsForRun = HideSettingsWindowForRun();
        SetCaptureExclusion(exclude: true);

        IntPtr focusTarget = region is { AnchorWindowHandle: var ah } && ah != IntPtr.Zero
            ? ah
            : cursorContext is { RootWindowHandle: var ch } && ch != IntPtr.Zero
                ? ch
                : targetHwnd;
        if (!dryRun && focusTarget != IntPtr.Zero && NativeMethods.IsWindowVisible(focusTarget))
        {
            NativeMethods.SetForegroundWindow(focusTarget);
        }

        await Task.Delay(40);

        try
        {
            await _agentController.RunAsync(instruction, dryRun, targetHwnd, _runCts.Token, region, cursorContext);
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
            string diagError = ex is System.Net.Http.HttpRequestException or TimeoutException
                ? $"{ex.GetType().Name}: {ex.Message}"
                : ex.ToString();
            WriteDiagnosticLog($"Run error: {diagError}");
            string friendly = UserFacingFormatter.FormatError(ex);
            AppendActivity(friendly);
            _overlayWindow.ShowToast("Something went wrong", friendly, OverlayAccent.DryRun, durationMs: 5000);
        }
        finally
        {
            SetCaptureExclusion(exclude: false);
            if (hidSettingsForRun && _pendingUserAction is null)
            {
                RestoreSettingsWindowAfterRun();
            }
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

        ClearPendingUserAction(clearHighlight: true, notifyController: true);
        bool dryRun = DryRunCheckBox.IsChecked == true;
        IntPtr targetHwnd = _lastExternalForegroundWindow;

        _runCts = new CancellationTokenSource();
        _killSwitch.AttachCancellationSource(_runCts);
        SetRunningUiState(true);
        bool hidSettingsForRun = HideSettingsWindowForRun();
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
            if (hidSettingsForRun && _pendingUserAction is null)
            {
                RestoreSettingsWindowAfterRun();
            }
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
            _pendingCursorContextTask = null;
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
            ClearPendingUserAction(clearHighlight: true, notifyController: true);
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

    private void OnExternalUsageChanged(TokenUsageSnapshot usage)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => UpdateInfoPopover(usage));
            return;
        }

        UpdateInfoPopover(usage);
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

    public static string FormatSessionSpend(TokenUsageSnapshot usage)
    {
        if (usage.HasUnknownPrice)
        {
            return usage.KnownCostUsd > 0
                ? $"${usage.KnownCostUsd:F4} + {CostEstimate.PriceUnknownText}"
                : CostEstimate.PriceUnknownText;
        }

        return usage.LastTurnCostUsd > 0 && usage.TurnCount > 1
            ? $"${usage.EstimatedCostUsd:F4} (+${usage.LastTurnCostUsd:F4})"
            : $"${usage.EstimatedCostUsd:F4}";
    }

    private void UpdateInfoPopover(TokenUsageSnapshot usage)
    {
        InfoSpendText.Text = FormatSessionSpend(usage);

        if (usage.LastTurnTokensPerSecond > 0)
        {
            if (usage.LastTurnTtftMs > 0)
            {
                double ttftSecs = usage.LastTurnTtftMs / 1000.0;
                InfoSpeedText.Text = $"{usage.LastTurnTokensPerSecond:F1} tok/s · {ttftSecs:F1}s TTFT";
            }
            else
            {
                double secs = usage.LastTurnDurationMs / 1000.0;
                InfoSpeedText.Text = $"{usage.LastTurnTokensPerSecond:F1} tok/s · {secs:F1}s";
            }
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
        int widgets = _artifactPresenter?.ActiveArtifactCount ?? 0;
        int watchers = _screenWatcher?.ActiveWatcherCount ?? 0;
        var pinParts = new List<string>();
        if (pins > 0) pinParts.Add(pins == 1 ? "1 highlight" : $"{pins} highlights");
        if (widgets > 0) pinParts.Add(widgets == 1 ? "1 interactive" : $"{widgets} interactive");
        if (watchers > 0) pinParts.Add(watchers == 1 ? "1 watcher" : $"{watchers} watchers");
        InfoPinsText.Text = pinParts.Count == 0 ? "None" : string.Join(" · ", pinParts);

        bool usesGpu = _voiceService.HardwareSummary.Contains("[GPU", StringComparison.OrdinalIgnoreCase);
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
            AgentRunState.NeedsApproval => "Needs your OK",
            AgentRunState.NeedsUserAction => "Waiting for you",
            _ => "Ready"
        };

        Color dot = state switch
        {
            AgentRunState.NeedsApproval => Color.FromRgb(0xFA, 0xCC, 0x15),
            AgentRunState.NeedsUserAction => Color.FromRgb(0xF5, 0x9E, 0x0B),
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
        UpdateClearPromptButtonVisibility();
        SelectAreaButton.IsEnabled = !running;
        DryRunCheckBox.IsEnabled = !running;
        ConfirmVoiceCheckBox.IsEnabled = !running;
        ContinueButton.Visibility = !running && _agentController?.CanContinue == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        NewThreadButton.Visibility = !running && _agentController?.HasActiveThread == true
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
            SettingsButton,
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
        _killSwitch.ScrollKeyPressed -= OnScrollKeyPressed;
        _dismissBar.ClearRequested -= OnClearAnnotationsRequested;
        if (_settingsStore is not null)
        {
            _settingsStore.SettingsChanged -= OnUserSettingsChanged;
        }

        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Close();
        }
        _settingsWindow = null;

        _artifactPresenter?.CloseArtifacts();

        if (_agentController is not null)
        {
            _agentController.LogMessage -= WriteDiagnosticLog;
            _agentController.ActivityMessage -= AppendActivity;
            _agentController.StateChanged -= OnAgentStateChanged;
            _agentController.UsageChanged -= OnExternalUsageChanged;
            _agentController.UserActionNeeded -= OnUserActionNeeded;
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
