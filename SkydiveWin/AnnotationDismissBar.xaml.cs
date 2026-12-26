using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using SkydiveWin.Interop;

namespace SkydiveWin;

/// <summary>
/// Separate compact interactive HWND (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, excluded from screen capture)
/// that floats cleanly when persistent annotations are pinned on screen so the user can dismiss them
/// with one click without ever stealing focus from their active app.
/// </summary>
public partial class AnnotationDismissBar : Window
{
    private IntPtr _hwnd;

    public event Action? ClearRequested;

    public AnnotationDismissBar()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionAtBottomCenter();
        Closed += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible)
            {
                PositionAtBottomCenter();
            }
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void UpdatePinCount(int count, string clearHotkeyHint = "Ctrl+Shift+C") =>
        UpdateCounts(count, 0, clearHotkeyHint);

    public void UpdateCounts(int pinnedHighlights, int activeArtifacts, string clearHotkeyHint = "Ctrl+Shift+C")
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => UpdateCounts(pinnedHighlights, activeArtifacts, clearHotkeyHint));
            return;
        }

        int total = Math.Max(0, pinnedHighlights) + Math.Max(0, activeArtifacts);
        if (total <= 0)
        {
            if (IsVisible)
            {
                Hide();
            }
            return;
        }

        PinCountText.Text = (pinnedHighlights, activeArtifacts) switch
        {
            (> 0, > 0) => $"{total} onscreen overlays",
            (0, 1) => "1 interactive view",
            (0, > 1) => $"{activeArtifacts} interactive views",
            (1, 0) => "1 pinned highlight",
            _ => $"{pinnedHighlights} pinned highlights"
        };
        ClearPinsButton.ToolTip = $"Clear all onscreen overlays ({clearHotkeyHint})";

        if (!IsVisible)
        {
            Show();
        }

        PositionAtBottomCenter();
    }

    private void PositionAtBottomCenter()
    {
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : 210;
        double h = ActualHeight > 0 ? ActualHeight : 44;

        Left = workArea.Left + Math.Max(12, (workArea.Width - w) / 2.0);
        Top = workArea.Bottom - h - 10;

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);
        }
    }

    private void ClearPinsButton_Click(object sender, RoutedEventArgs e)
    {
        ClearRequested?.Invoke();
    }
}
