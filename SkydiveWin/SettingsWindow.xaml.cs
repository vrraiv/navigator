using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class SettingsWindow : Window
{
    private readonly UserSettingsStore? _settingsStore;
    private readonly AppSettings _initialSettings;
    private readonly SettingsDraft _initialDraft;
    private readonly TurnCostEstimator _estimator;
    private readonly double? _todayUtcSpendUsd;
    private readonly List<(RunLengthPreset Preset, RadioButton Radio, TextBlock EstimateText)> _runLengthRows = new();

    private IntPtr _hwnd;
    private bool _excludeFromCapture;
    private bool _initializing;

    public bool IsExcludedFromCapture { get; private set; }
    public AppSettings? SavedSettings { get; private set; }

    public SettingsWindow(
        UserSettingsStore? settingsStore,
        AppSettings currentSettings,
        string? ledgerFilePath = null,
        double? todayUtcSpendUsd = null,
        bool excludeFromCapture = false,
        TurnCostEstimator? estimator = null)
    {
        InitializeComponent();

        _settingsStore = settingsStore;
        _initialSettings = (settingsStore?.Current ?? currentSettings).Clone();
        _initialSettings.SanitizeInPlace();
        _initialDraft = SettingsFormState.FromSettings(_initialSettings);
        _todayUtcSpendUsd = todayUtcSpendUsd;
        _excludeFromCapture = excludeFromCapture;
        _estimator = estimator ?? TurnCostEstimator.LoadFromFile(ledgerFilePath ?? UsageLedger.GetDefaultLedgerPath());

        PopulateControlsFromDraft(_initialDraft);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        // Fit cleanly inside the monitor work area at any DPI scaling (e.g. 125% / 150% on 1080p laptops).
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 300 && workArea.Height > 300)
        {
            MaxWidth = Math.Max(480, workArea.Width - 32);
            MaxHeight = Math.Max(420, workArea.Height - 32);
            if (Width > MaxWidth) Width = MaxWidth;
            if (Height > MaxHeight) Height = MaxHeight;
            Left = workArea.Left + (workArea.Width - Width) / 2.0;
            Top = workArea.Top + (workArea.Height - Height) / 2.0;
        }

        SetCaptureExclusion(_excludeFromCapture);
    }

    public bool SetCaptureExclusion(bool exclude)
    {
        _excludeFromCapture = exclude;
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

    private void PopulateControlsFromDraft(SettingsDraft draft)
    {
        _initializing = true;
        try
        {
            var modelOptions = SettingsFormState.GetStartingModelOptions(draft.StartingModelId);
            ModelComboBox.ItemsSource = modelOptions;
            ModelComboBox.SelectedValue = modelOptions
                .FirstOrDefault(m => m.ModelId.Equals(draft.StartingModelId, StringComparison.OrdinalIgnoreCase))?.ModelId
                ?? modelOptions[0].ModelId;

            EffortDefaultRadio.IsChecked = string.IsNullOrWhiteSpace(draft.Effort);
            EffortLowRadio.IsChecked = draft.Effort.Equals("low", StringComparison.OrdinalIgnoreCase);
            EffortMediumRadio.IsChecked = draft.Effort.Equals("medium", StringComparison.OrdinalIgnoreCase);
            EffortHighRadio.IsChecked = draft.Effort.Equals("high", StringComparison.OrdinalIgnoreCase);

            BuildRunLengthRows(draft.MaxTurns);

            MaxCostTextBox.Text = draft.MaxCostUsdText;
            MaxSessionCostTextBox.Text = draft.MaxSessionCostUsdText;
            MaxDailyCostTextBox.Text = draft.MaxDailyCostUsdText;
            DailySpendHintText.Text = _todayUtcSpendUsd.HasValue
                ? string.Format(CultureInfo.InvariantCulture, "$0.01 – $250.00 · Today ${0:F2}", _todayUtcSpendUsd.Value)
                : "$0.01 – $250.00";

            var approvalOptions = SettingsFormState.GetTimeoutOptions(draft.ApprovalTimeoutSeconds);
            ApprovalTimeoutComboBox.ItemsSource = approvalOptions;
            ApprovalTimeoutComboBox.SelectedValue = draft.ApprovalTimeoutSeconds;

            var sendGuardOptions = SettingsFormState.GetTimeoutOptions(draft.SendGuardTimeoutSeconds);
            SendGuardTimeoutComboBox.ItemsSource = sendGuardOptions;
            SendGuardTimeoutComboBox.SelectedValue = draft.SendGuardTimeoutSeconds;

            var pttOptions = SettingsFormState.GetPushToTalkOptions(draft.PushToTalkHotkey);
            PushToTalkComboBox.ItemsSource = pttOptions;
            PushToTalkComboBox.SelectedValue = SettingsFormState.MatchPushToTalkOptionValue(pttOptions, draft.PushToTalkHotkey);

            ToggleHotkeyTextBox.Text = draft.ToggleWindowHotkey;
            RegionHotkeyTextBox.Text = draft.RegionSelectHotkey;
            ClearOverlaysHotkeyTextBox.Text = draft.ClearAnnotationsHotkey;

            HideValidationError();
        }
        finally
        {
            _initializing = false;
        }

        RefreshRunLengthEstimates();
    }

    private void BuildRunLengthRows(int selectedTurns)
    {
        RunLengthRowsPanel.Children.Clear();
        _runLengthRows.Clear();

        var presets = SettingsFormState.GetRunLengthOptions(selectedTurns);
        for (int i = 0; i < presets.Count; i++)
        {
            RunLengthPreset preset = presets[i];
            var rowGrid = new Grid
            {
                Margin = new Thickness(0, i == 0 ? 1 : 5, 0, i == presets.Count - 1 ? 1 : 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var radio = new RadioButton
            {
                GroupName = "RunLengthGroup",
                Content = preset.DisplayLabel,
                IsChecked = preset.Turns == selectedTurns,
                Style = (Style)FindResource("RunLengthRadioStyle"),
                Tag = preset.Turns
            };
            Grid.SetColumn(radio, 0);

            var estText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(estText, 1);

            rowGrid.MouseLeftButtonUp += (_, _) => radio.IsChecked = true;

            rowGrid.Children.Add(radio);
            rowGrid.Children.Add(estText);
            RunLengthRowsPanel.Children.Add(rowGrid);
            _runLengthRows.Add((preset, radio, estText));
        }

        if (!_runLengthRows.Any(r => r.Radio.IsChecked == true) && _runLengthRows.Count > 0)
        {
            _runLengthRows[0].Radio.IsChecked = true;
        }
    }

    private void RefreshRunLengthEstimates()
    {
        string selectedModel = (ModelComboBox.SelectedValue as string) ?? _initialSettings.Model;
        string basisNote = string.Empty;

        foreach (var (preset, _, estText) in _runLengthRows)
        {
            RunLengthCostEstimate est = _estimator.EstimateForModel(selectedModel, preset.Turns, _initialSettings);
            estText.Text = est.Text;
            estText.Foreground = est.Basis switch
            {
                EstimateBasis.DirectModelHistory or EstimateBasis.RepricedFromRecentUsage =>
                    new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)),
                EstimateBasis.PriceUnknown =>
                    new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)),
                _ =>
                    new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
            };
            basisNote = est.BasisNote;
        }

        EstimateBasisText.Text = basisNote;
    }

    public SettingsDraft ReadCurrentDraft()
    {
        string selectedModel = (ModelComboBox.SelectedValue as string) ?? _initialSettings.Model;
        int selectedTurns = _runLengthRows.FirstOrDefault(r => r.Radio.IsChecked == true).Preset?.Turns ?? _initialSettings.MaxTurns;
        string effort = EffortDefaultRadio.IsChecked == true
            ? string.Empty
            : EffortLowRadio.IsChecked == true
                ? "low"
                : EffortHighRadio.IsChecked == true
                    ? "high"
                    : "medium";
        int approvalTimeout = ApprovalTimeoutComboBox.SelectedValue is int at ? at : _initialSettings.ApprovalTimeoutSeconds;
        int sendGuardTimeout = SendGuardTimeoutComboBox.SelectedValue is int st ? st : _initialSettings.SendGuardTimeoutSeconds;
        string ptt = (PushToTalkComboBox.SelectedValue as string) ?? _initialSettings.PushToTalkHotkey;

        return new SettingsDraft(
            StartingModelId: selectedModel,
            MaxTurns: selectedTurns,
            Effort: effort,
            MaxCostUsdText: MaxCostTextBox.Text,
            MaxSessionCostUsdText: MaxSessionCostTextBox.Text,
            MaxDailyCostUsdText: MaxDailyCostTextBox.Text,
            ApprovalTimeoutSeconds: approvalTimeout,
            SendGuardTimeoutSeconds: sendGuardTimeout,
            PushToTalkHotkey: ptt,
            ToggleWindowHotkey: ToggleHotkeyTextBox.Text,
            RegionSelectHotkey: RegionHotkeyTextBox.Text,
            ClearAnnotationsHotkey: ClearOverlaysHotkeyTextBox.Text);
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        RefreshRunLengthEstimates();
    }

    private void ChordHotkeyTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb)
        {
            return;
        }

        Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;

        // Keep Tab / Shift+Tab / Escape working normally for navigation and cancel.
        if (actualKey == Key.Tab || (actualKey == Key.Escape && Keyboard.Modifiers == ModifierKeys.None))
        {
            return;
        }

        string? captured = SettingsFormState.FormatCapturedChord(Keyboard.Modifiers, e.Key, e.SystemKey);
        if (!string.IsNullOrWhiteSpace(captured))
        {
            tb.Text = captured;
            tb.CaretIndex = captured.Length;
            HideValidationError();
            e.Handled = true;
        }
    }

    private void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettings baseDefaults = AppSettings.LoadFromBasePath(_settingsStore?.BaseSettingsPath);
        PopulateControlsFromDraft(SettingsFormState.ResetDefaultsDraft(baseDefaults));
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsDraft draft = ReadCurrentDraft();
        if (_settingsStore is not null)
        {
            SettingsSaveResult result = SettingsFormState.SaveToStore(_settingsStore, draft, _initialDraft);
            if (!result.Saved || result.UpdatedSettings is null)
            {
                ShowValidationError(result.ErrorMessage ?? "Please check your settings and try again.");
                return;
            }

            SavedSettings = result.UpdatedSettings;
            Close();
            return;
        }

        SettingsValidationResult validation = SettingsFormState.Validate(draft);
        if (!validation.IsValid || validation.Update is null)
        {
            ShowValidationError(validation.ErrorMessage ?? "Please check your settings and try again.");
            return;
        }

        AppSettings updated = _initialSettings.Clone();
        validation.Update.ApplyTo(updated);
        updated.SanitizeInPlace();
        SavedSettings = updated;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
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

    private void ShowValidationError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideValidationError()
    {
        ValidationErrorText.Text = string.Empty;
        ValidationErrorBanner.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Verifies that every header, form, and footer control lays out cleanly inside the Settings window viewport
    /// with non-zero dimensions and zero horizontal clipping (for 125% DPI scaling layout checks).
    /// </summary>
    public bool VerifyControlsWithinViewport(out string detail)
    {
        UpdateLayout();
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            detail = $"invalid window size {ActualWidth:F0}x{ActualHeight:F0}";
            return false;
        }

        var pinnedControls = new (string Name, FrameworkElement Element)[]
        {
            ("CloseHeaderButton", CloseHeaderButton),
            ("ResetDefaultsButton", ResetDefaultsButton),
            ("CancelButton", CancelButton),
            ("SaveButton", SaveButton)
        };

        foreach (var (name, el) in pinnedControls)
        {
            if (el.ActualWidth <= 0 || el.ActualHeight <= 0)
            {
                detail = $"{name} collapsed ({el.ActualWidth:F0}x{el.ActualHeight:F0})";
                return false;
            }

            Point tl = el.TranslatePoint(new Point(0, 0), this);
            Point br = el.TranslatePoint(new Point(el.ActualWidth, el.ActualHeight), this);
            if (tl.X < -1 || tl.Y < -1 || br.X > ActualWidth + 1 || br.Y > ActualHeight + 1)
            {
                detail = $"{name} outside window [{tl.X:F0},{tl.Y:F0}..{br.X:F0},{br.Y:F0}] vs {ActualWidth:F0}x{ActualHeight:F0}";
                return false;
            }
        }

        var formControls = new List<(string Name, FrameworkElement Element)>
        {
            ("ModelComboBox", ModelComboBox),
            ("EffortDefaultRadio", EffortDefaultRadio),
            ("EffortLowRadio", EffortLowRadio),
            ("EffortMediumRadio", EffortMediumRadio),
            ("EffortHighRadio", EffortHighRadio),
            ("EstimateBasisText", EstimateBasisText),
            ("MaxCostTextBox", MaxCostTextBox),
            ("MaxSessionCostTextBox", MaxSessionCostTextBox),
            ("MaxDailyCostTextBox", MaxDailyCostTextBox),
            ("ApprovalTimeoutComboBox", ApprovalTimeoutComboBox),
            ("SendGuardTimeoutComboBox", SendGuardTimeoutComboBox),
            ("PushToTalkComboBox", PushToTalkComboBox),
            ("ToggleHotkeyTextBox", ToggleHotkeyTextBox),
            ("RegionHotkeyTextBox", RegionHotkeyTextBox),
            ("ClearOverlaysHotkeyTextBox", ClearOverlaysHotkeyTextBox)
        };

        foreach (var (preset, radio, estText) in _runLengthRows)
        {
            formControls.Add(($"RunLength_{preset.Turns}_Radio", radio));
            formControls.Add(($"RunLength_{preset.Turns}_Est", estText));
        }

        foreach (var (name, el) in formControls)
        {
            if (el.ActualWidth <= 0 || el.ActualHeight <= 0)
            {
                detail = $"{name} collapsed ({el.ActualWidth:F0}x{el.ActualHeight:F0})";
                return false;
            }

            Point tl = el.TranslatePoint(new Point(0, 0), this);
            Point br = el.TranslatePoint(new Point(el.ActualWidth, el.ActualHeight), this);
            if (tl.X < -1 || br.X > ActualWidth + 1)
            {
                detail = $"{name} clipped horizontally [{tl.X:F0}..{br.X:F0}] vs width {ActualWidth:F0}";
                return false;
            }
        }

        bool fitsWithoutScroll = ContentScrollViewer.ScrollableHeight <= 1.0;
        detail = $"size={ActualWidth:F0}x{ActualHeight:F0}, controls={pinnedControls.Length + formControls.Count}, scrollableH={ContentScrollViewer.ScrollableHeight:F1}, fitsWithoutScroll={fitsWithoutScroll}";
        return true;
    }
}
