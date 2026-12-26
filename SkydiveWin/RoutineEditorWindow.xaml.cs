using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using SkydiveWin.Interop;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class RoutineEditorWindow : Window
{
    public RoutineDraft? ApprovedDraft { get; private set; }

    public RoutineEditorWindow(RoutineDraft initialDraft)
    {
        InitializeComponent();
        NameBox.Text = initialDraft.Name;
        TriggerBox.Text = initialDraft.TriggerPhrase;
        GoalBox.Text = initialDraft.Goal;
        StepsBox.Text = string.Join(Environment.NewLine, initialDraft.Steps);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var steps = StepsBox.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            ApprovedDraft = RoutineService.ValidateAndSanitizeDraft(new RoutineDraft(
                NameBox.Text,
                TriggerBox.Text,
                GoalBox.Text,
                steps));
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Navigator", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
