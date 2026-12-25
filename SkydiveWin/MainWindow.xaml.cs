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
    private readonly List<string> _logEntries = new();
    private readonly DispatcherTimer _foregroundTracker;
    private readonly string _logFilePath;

    private IAgentController? _agentController;
    private CancellationTokenSource? _runCts;
    private IntPtr _hwnd;
    private IntPtr _lastExternalForegroundWindow;

    public MainWindow()
        : this(AppSettings.Load(), null)
    {
    }

    public MainWindow(AppSettings settings, IAgentController? agentController)
    {
        InitializeComponent();

        _settings = settings;
        _overlayWindow = new OverlayWindow();
        _killSwitch = new KillSwitchService();
        _logFilePath = ResolveSessionLogFilePath();

        ModelBadgeText.Text = _settings.Model;

        if (agentController is not null)
        {
            AttachAgentController(agentController);
        }

        _killSwitch.Triggered += OnKillSwitchTriggered;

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
        if (!hasKey)
        {
            AppendLog("Warning: ANTHROPIC_API_KEY is not set in environment variables.");
        }

        InstructionTextBox.Focus();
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
        else
        {
            _ = StartAgentRunAsync();
        }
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

    private void OnKillSwitchTriggered(string reason)
    {
        Dispatcher.InvokeAsync(() =>
        {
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
        HeaderStateLabel.Text = dryRun && state is not (AgentRunState.Idle or AgentRunState.Stopped)
            ? $"{state} (Dry)"
            : state.ToString();

        Color dot = state switch
        {
            AgentRunState.Thinking => Color.FromRgb(0x38, 0xBD, 0xF8),
            AgentRunState.Clicking => dryRun ? Color.FromRgb(0xFB, 0x92, 0x3C) : Color.FromRgb(0x22, 0xD3, 0xEE),
            AgentRunState.Typing => Color.FromRgb(0x34, 0xD3, 0x99),
            AgentRunState.Scrolling => Color.FromRgb(0xA7, 0x8B, 0xFA),
            AgentRunState.Annotating => Color.FromRgb(0xFB, 0xBF, 0x24),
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
        _killSwitch.TriggerManual("Window closed");
        _killSwitch.Dispose();
        _overlayWindow.Close();
    }
}
