using System.Globalization;
using System.Windows.Input;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public sealed record RunLengthPreset(string Name, int Turns, bool IsCustom = false)
{
    public string DisplayLabel => IsCustom
        ? $"Custom ({Turns} turns)"
        : $"{Name} ({Turns} turns)";
}

public sealed record EffortOption(string Value, string Label);

public sealed record ApprovalTimeoutOption(int Seconds, string Label, bool IsCustom = false)
{
    public override string ToString() => Label;
}

public sealed record PushToTalkOption(string Value, string DisplayName, bool IsCustom = false)
{
    public override string ToString() => DisplayName;
}

public sealed record SettingsDraft(
    string StartingModelId,
    int MaxTurns,
    string Effort,
    string MaxCostUsdText,
    string MaxSessionCostUsdText,
    string MaxDailyCostUsdText,
    int ApprovalTimeoutSeconds,
    int SendGuardTimeoutSeconds,
    string PushToTalkHotkey,
    string ToggleWindowHotkey,
    string RegionSelectHotkey,
    string ClearAnnotationsHotkey);

public sealed record ValidatedSettingsUpdate(
    string StartingModelId,
    int MaxTurns,
    string Effort,
    double MaxCostUsd,
    double MaxSessionCostUsd,
    double MaxDailyCostUsd,
    int ApprovalTimeoutSeconds,
    int SendGuardTimeoutSeconds,
    string PushToTalkHotkey,
    string ToggleWindowHotkey,
    string RegionSelectHotkey,
    string ClearAnnotationsHotkey)
{
    /// <summary>
    /// Applies ONLY the settings owned by the Settings window.
    /// Deliberately never touches safeguard flags (GateMessagingSend, GateConsequentialClicks) or unrelated fields.
    /// </summary>
    public void ApplyTo(AppSettings target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Model = StartingModelId;
        target.MaxTurns = MaxTurns;
        target.Effort = Effort;
        target.MaxCostUsd = MaxCostUsd;
        target.MaxSessionCostUsd = MaxSessionCostUsd;
        target.MaxDailyCostUsd = MaxDailyCostUsd;
        target.ApprovalTimeoutSeconds = ApprovalTimeoutSeconds;
        target.SendGuardTimeoutSeconds = SendGuardTimeoutSeconds;
        target.PushToTalkHotkey = PushToTalkHotkey;
        target.ToggleWindowHotkey = ToggleWindowHotkey;
        target.RegionSelectHotkey = RegionSelectHotkey;
        target.ClearAnnotationsHotkey = ClearAnnotationsHotkey;
    }

    /// <summary>
    /// Applies ONLY the Settings-window fields that differ from <paramref name="baseline"/>, so unrelated fields
    /// (including concurrent hand edits to user-settings.json while the window was open) are never overwritten.
    /// Returns true if at least one field changed.
    /// </summary>
    public bool ApplyChangedTo(AppSettings target, ValidatedSettingsUpdate baseline)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(baseline);

        bool changed = false;
        if (!string.Equals(StartingModelId, baseline.StartingModelId, StringComparison.OrdinalIgnoreCase))
        {
            target.Model = StartingModelId;
            changed = true;
        }

        if (MaxTurns != baseline.MaxTurns)
        {
            target.MaxTurns = MaxTurns;
            changed = true;
        }

        if (!string.Equals(Effort, baseline.Effort, StringComparison.OrdinalIgnoreCase))
        {
            target.Effort = Effort;
            changed = true;
        }

        if (Math.Abs(MaxCostUsd - baseline.MaxCostUsd) > 1e-9)
        {
            target.MaxCostUsd = MaxCostUsd;
            changed = true;
        }

        if (Math.Abs(MaxSessionCostUsd - baseline.MaxSessionCostUsd) > 1e-9)
        {
            target.MaxSessionCostUsd = MaxSessionCostUsd;
            changed = true;
        }

        if (Math.Abs(MaxDailyCostUsd - baseline.MaxDailyCostUsd) > 1e-9)
        {
            target.MaxDailyCostUsd = MaxDailyCostUsd;
            changed = true;
        }

        if (ApprovalTimeoutSeconds != baseline.ApprovalTimeoutSeconds)
        {
            target.ApprovalTimeoutSeconds = ApprovalTimeoutSeconds;
            changed = true;
        }

        if (SendGuardTimeoutSeconds != baseline.SendGuardTimeoutSeconds)
        {
            target.SendGuardTimeoutSeconds = SendGuardTimeoutSeconds;
            changed = true;
        }

        if (!string.Equals(PushToTalkHotkey, baseline.PushToTalkHotkey, StringComparison.OrdinalIgnoreCase))
        {
            target.PushToTalkHotkey = PushToTalkHotkey;
            changed = true;
        }

        if (!string.Equals(ToggleWindowHotkey, baseline.ToggleWindowHotkey, StringComparison.OrdinalIgnoreCase))
        {
            target.ToggleWindowHotkey = ToggleWindowHotkey;
            changed = true;
        }

        if (!string.Equals(RegionSelectHotkey, baseline.RegionSelectHotkey, StringComparison.OrdinalIgnoreCase))
        {
            target.RegionSelectHotkey = RegionSelectHotkey;
            changed = true;
        }

        if (!string.Equals(ClearAnnotationsHotkey, baseline.ClearAnnotationsHotkey, StringComparison.OrdinalIgnoreCase))
        {
            target.ClearAnnotationsHotkey = ClearAnnotationsHotkey;
            changed = true;
        }

        return changed;
    }
}

public sealed record SettingsValidationResult(
    bool IsValid,
    string? ErrorMessage,
    ValidatedSettingsUpdate? Update)
{
    public static SettingsValidationResult Valid(ValidatedSettingsUpdate update) =>
        new(true, null, update);

    public static SettingsValidationResult Invalid(string errorMessage) =>
        new(false, errorMessage, null);
}

public sealed record SettingsSaveResult(
    bool Saved,
    string? ErrorMessage,
    AppSettings? UpdatedSettings);

/// <summary>
/// Pure view-model logic for Navigator's Settings window: option lists, validation, hotkey chord formatting,
/// and exact save mapping to UserSettingsStore. Safeguard switches (GateMessagingSend, GateConsequentialClicks)
/// are intentionally excluded from this surface.
/// </summary>
public static class SettingsFormState
{
    public const double MinSpendLimitUsd = 0.01;
    public const double MaxRequestSpendLimitUsd = 50.00;
    public const double MaxSessionSpendLimitUsd = 100.00;
    public const double MaxDailySpendLimitUsd = 250.00;

    public static readonly IReadOnlyList<RunLengthPreset> StandardRunLengthPresets =
    [
        new("Short", 20),
        new("Standard", 35),
        new("Long", 100),
        new("Maximum", 200)
    ];

    public static readonly IReadOnlyList<EffortOption> EffortOptions =
    [
        new("", "Default"),
        new("low", "Low"),
        new("medium", "Medium"),
        new("high", "High")
    ];

    public static readonly IReadOnlyList<ApprovalTimeoutOption> StandardTimeoutOptions =
    [
        new(0, "No timeout (wait for me)"),
        new(30, "30 seconds"),
        new(60, "1 minute"),
        new(180, "3 minutes"),
        new(300, "5 minutes"),
        new(600, "10 minutes")
    ];

    public static readonly IReadOnlyList<PushToTalkOption> StandardPushToTalkOptions =
    [
        new("RightAlt", "Right Alt"),
        new("LeftAlt", "Left Alt"),
        new("RightCtrl", "Right Ctrl"),
        new("RightShift", "Right Shift"),
        new("CapsLock", "Caps Lock"),
        new("Pause", "Pause"),
        new("Insert", "Insert"),
        new("F8", "F8"),
        new("F9", "F9")
    ];

    public static IReadOnlyList<StartingModelOption> GetStartingModelOptions(string? currentModelId)
    {
        var list = new List<StartingModelOption>(ModelPricing.StartingModelOptions);
        string current = (currentModelId ?? string.Empty).Trim();
        if (current.Length > 0
            && !list.Any(o => o.ModelId.Equals(current, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(new StartingModelOption(
                current,
                ModelPricing.FormatPlainName(current),
                "Configured in user-settings.json"));
        }

        return list;
    }

    public static IReadOnlyList<RunLengthPreset> GetRunLengthOptions(int currentMaxTurns)
    {
        var list = new List<RunLengthPreset>(StandardRunLengthPresets);
        if (currentMaxTurns is >= 1 and <= 200 && !list.Any(p => p.Turns == currentMaxTurns))
        {
            list.Add(new RunLengthPreset("Custom", currentMaxTurns, IsCustom: true));
            list.Sort((a, b) => a.Turns.CompareTo(b.Turns));
        }

        return list;
    }

    public static IReadOnlyList<ApprovalTimeoutOption> GetTimeoutOptions(int currentSeconds)
    {
        var list = new List<ApprovalTimeoutOption>(StandardTimeoutOptions);
        int clamped = currentSeconds <= 0 ? 0 : Math.Clamp(currentSeconds, 10, 600);
        if (!list.Any(o => o.Seconds == clamped))
        {
            list.Add(new ApprovalTimeoutOption(clamped, FormatTimeoutLabel(clamped), IsCustom: true));
            list.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
        }

        return list;
    }

    public static IReadOnlyList<PushToTalkOption> GetPushToTalkOptions(string? currentHotkey)
    {
        var list = new List<PushToTalkOption>(StandardPushToTalkOptions);
        string current = (currentHotkey ?? string.Empty).Trim();
        if (current.Length > 0 && !list.Any(o => MatchesPushToTalkOption(o.Value, current)))
        {
            list.Add(new PushToTalkOption(current, UserFacingFormatter.FormatHotkeyForDisplay(current), IsCustom: true));
        }

        return list;
    }

    public static string MatchPushToTalkOptionValue(IReadOnlyList<PushToTalkOption> options, string? currentHotkey)
    {
        string current = (currentHotkey ?? string.Empty).Trim();
        foreach (PushToTalkOption opt in options)
        {
            if (MatchesPushToTalkOption(opt.Value, current))
            {
                return opt.Value;
            }
        }

        return options.Count > 0 ? options[0].Value : "RightAlt";
    }

    public static SettingsDraft FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings clean = settings.Clone();
        clean.SanitizeInPlace();

        return new SettingsDraft(
            StartingModelId: clean.Model,
            MaxTurns: clean.MaxTurns,
            Effort: clean.Effort,
            MaxCostUsdText: clean.MaxCostUsd.ToString("0.00", CultureInfo.InvariantCulture),
            MaxSessionCostUsdText: clean.MaxSessionCostUsd.ToString("0.00", CultureInfo.InvariantCulture),
            MaxDailyCostUsdText: clean.MaxDailyCostUsd.ToString("0.00", CultureInfo.InvariantCulture),
            ApprovalTimeoutSeconds: clean.ApprovalTimeoutSeconds,
            SendGuardTimeoutSeconds: clean.SendGuardTimeoutSeconds,
            PushToTalkHotkey: clean.PushToTalkHotkey,
            ToggleWindowHotkey: clean.ToggleWindowHotkey,
            RegionSelectHotkey: clean.RegionSelectHotkey,
            ClearAnnotationsHotkey: clean.ClearAnnotationsHotkey);
    }

    public static SettingsDraft ResetDefaultsDraft(AppSettings? baseDefaults = null)
    {
        AppSettings defaults = baseDefaults is not null ? baseDefaults.Clone() : new AppSettings();
        defaults.SanitizeInPlace();
        return FromSettings(defaults);
    }

    public static SettingsValidationResult Validate(SettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        string modelId = (draft.StartingModelId ?? string.Empty).Trim();
        if (modelId.Length == 0)
        {
            return SettingsValidationResult.Invalid("Choose a starting model.");
        }

        if (draft.MaxTurns is < 1 or > 200)
        {
            return SettingsValidationResult.Invalid("Run length must be between 1 and 200 turns.");
        }

        string effort = (draft.Effort ?? string.Empty).Trim().ToLowerInvariant();
        if (effort is not ("" or "low" or "medium" or "high"))
        {
            return SettingsValidationResult.Invalid("Choose Default, Low, Medium, or High effort.");
        }

        if (!TryParseSpendLimit(draft.MaxCostUsdText, MinSpendLimitUsd, MaxRequestSpendLimitUsd, out double maxCostUsd))
        {
            return SettingsValidationResult.Invalid("Per-request limit must be between $0.01 and $50.00 (use a decimal point, e.g. 1.00).");
        }

        if (!TryParseSpendLimit(draft.MaxSessionCostUsdText, MinSpendLimitUsd, MaxSessionSpendLimitUsd, out double maxSessionCostUsd))
        {
            return SettingsValidationResult.Invalid("Per-session limit must be between $0.01 and $100.00 (use a decimal point, e.g. 3.00).");
        }

        if (!TryParseSpendLimit(draft.MaxDailyCostUsdText, MinSpendLimitUsd, MaxDailySpendLimitUsd, out double maxDailyCostUsd))
        {
            return SettingsValidationResult.Invalid("Per-day limit must be between $0.01 and $250.00 (use a decimal point, e.g. 5.00).");
        }

        if (draft.ApprovalTimeoutSeconds != 0 && draft.ApprovalTimeoutSeconds is < 10 or > 600)
        {
            return SettingsValidationResult.Invalid("Action approval timeout must be No timeout or between 10 and 600 seconds.");
        }

        if (draft.SendGuardTimeoutSeconds != 0 && draft.SendGuardTimeoutSeconds is < 10 or > 600)
        {
            return SettingsValidationResult.Invalid("Message send timeout must be No timeout or between 10 and 600 seconds.");
        }

        string ptt = (draft.PushToTalkHotkey ?? string.Empty).Trim();
        if (!KillSwitchService.TryResolveVirtualKey(ptt, out uint pttVk))
        {
            return SettingsValidationResult.Invalid("Choose a valid Push to talk key.");
        }

        if (!TryValidateChord(draft.ToggleWindowHotkey, "Show / hide Navigator", ptt, pttVk, out string toggleChord, out string? toggleErr))
        {
            return SettingsValidationResult.Invalid(toggleErr!);
        }

        if (!TryValidateChord(draft.RegionSelectHotkey, "Select screen area", ptt, pttVk, out string regionChord, out string? regionErr))
        {
            return SettingsValidationResult.Invalid(regionErr!);
        }

        if (!TryValidateChord(draft.ClearAnnotationsHotkey, "Clear onscreen overlays", ptt, pttVk, out string clearChord, out string? clearErr))
        {
            return SettingsValidationResult.Invalid(clearErr!);
        }

        string toggleNorm = CommandSurfacePolicy.NormalizeChord(toggleChord);
        string regionNorm = CommandSurfacePolicy.NormalizeChord(regionChord);
        string clearNorm = CommandSurfacePolicy.NormalizeChord(clearChord);

        if (toggleNorm.Equals(regionNorm, StringComparison.OrdinalIgnoreCase))
        {
            return SettingsValidationResult.Invalid("Show / hide Navigator and Select screen area can't use the same shortcut.");
        }

        if (toggleNorm.Equals(clearNorm, StringComparison.OrdinalIgnoreCase))
        {
            return SettingsValidationResult.Invalid("Show / hide Navigator and Clear onscreen overlays can't use the same shortcut.");
        }

        if (regionNorm.Equals(clearNorm, StringComparison.OrdinalIgnoreCase))
        {
            return SettingsValidationResult.Invalid("Select screen area and Clear onscreen overlays can't use the same shortcut.");
        }

        return SettingsValidationResult.Valid(new ValidatedSettingsUpdate(
            StartingModelId: modelId,
            MaxTurns: draft.MaxTurns,
            Effort: effort,
            MaxCostUsd: Math.Round(maxCostUsd, 4, MidpointRounding.AwayFromZero),
            MaxSessionCostUsd: Math.Round(maxSessionCostUsd, 4, MidpointRounding.AwayFromZero),
            MaxDailyCostUsd: Math.Round(maxDailyCostUsd, 4, MidpointRounding.AwayFromZero),
            ApprovalTimeoutSeconds: draft.ApprovalTimeoutSeconds,
            SendGuardTimeoutSeconds: draft.SendGuardTimeoutSeconds,
            PushToTalkHotkey: ptt,
            ToggleWindowHotkey: toggleChord,
            RegionSelectHotkey: regionChord,
            ClearAnnotationsHotkey: clearChord));
    }

    public static SettingsSaveResult SaveToStore(
        UserSettingsStore store,
        SettingsDraft draft,
        SettingsDraft? baselineDraft = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        SettingsValidationResult validation = Validate(draft);
        if (!validation.IsValid || validation.Update is null)
        {
            return new SettingsSaveResult(false, validation.ErrorMessage ?? "Invalid settings.", null);
        }

        ValidatedSettingsUpdate? baselineUpdate = null;
        if (baselineDraft is not null)
        {
            SettingsValidationResult baseVal = Validate(baselineDraft);
            if (baseVal.IsValid)
            {
                baselineUpdate = baseVal.Update;
            }
        }

        if (baselineUpdate is not null && validation.Update == baselineUpdate)
        {
            // Nothing changed in the Settings window — leave user-settings.json (and any comments in it) untouched.
            return new SettingsSaveResult(true, null, store.Current);
        }

        try
        {
            AppSettings updated = store.SaveChanges(s =>
            {
                if (baselineUpdate is not null)
                {
                    validation.Update.ApplyChangedTo(s, baselineUpdate);
                }
                else
                {
                    validation.Update.ApplyTo(s);
                }
            });
            return new SettingsSaveResult(true, null, updated);
        }
        catch (Exception ex)
        {
            return new SettingsSaveResult(false, $"Couldn't save settings: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Formats a captured WPF key combination (e.g. Ctrl+Alt+N) into a TrayIconService/KillSwitchService-compatible
    /// shortcut string, or returns null when the press is incomplete (bare modifier, missing Ctrl/Alt/Win, or Shift-only).
    /// </summary>
    public static string? FormatCapturedChord(ModifierKeys modifiers, Key rawKey, Key systemKey = Key.None)
    {
        Key key = rawKey == Key.System ? systemKey : rawKey;
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.DeadCharProcessed)
        {
            return null;
        }

        // Shift-only chords (e.g. Shift+C) would hijack uppercase typing in every app; require Ctrl, Alt, or Win.
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == ModifierKeys.None)
        {
            return null;
        }

        string? keyName = FormatKeyToken(key);
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return null;
        }

        var parts = new List<string>(5);
        if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(keyName);

        string candidate = string.Join('+', parts);
        return TrayIconService.TryParseHotKey(candidate, out _, out _) ? candidate : null;
    }

    public static string FormatTimeoutLabel(int seconds)
    {
        if (seconds <= 0)
        {
            return "No timeout (wait for me)";
        }

        if (seconds < 60)
        {
            return seconds == 1 ? "1 second" : $"{seconds} seconds";
        }

        int mins = seconds / 60;
        int rem = seconds % 60;
        if (rem == 0)
        {
            return mins == 1 ? "1 minute" : $"{mins} minutes";
        }

        return $"{mins} min {rem} sec";
    }

    private static bool TryParseSpendLimit(string? raw, double min, double max, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string cleaned = raw.Trim();
        if (cleaned.StartsWith('$'))
        {
            cleaned = cleaned[1..].Trim();
        }

        if (!double.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsed))
        {
            return false;
        }

        if (!double.IsFinite(parsed) || parsed < min || parsed > max)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    internal static bool TryValidateChord(
        string? raw,
        string label,
        string pushToTalkHotkey,
        uint pushToTalkVk,
        out string canonical,
        out string? error)
    {
        canonical = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"Enter a shortcut with Ctrl, Alt, or Win (like Ctrl+Alt+S) for {label}.";
            return false;
        }

        if (!TrayIconService.TryParseHotKey(raw.Trim(), out uint mods, out uint vk) || mods == 0 || vk == 0)
        {
            error = $"{label} shortcut must include Ctrl, Alt, or Win plus a key (for example Ctrl+Alt+Space).";
            return false;
        }

        // Shift alone (e.g. Shift+C) would hijack uppercase typing in every app.
        const uint nonShiftMods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_WIN;
        if ((mods & nonShiftMods) == 0)
        {
            error = $"{label} shortcut must include Ctrl, Alt, or Win (Shift alone blocks normal typing).";
            return false;
        }

        string formatted = CanonicalizeChordSpec(raw.Trim());
        if (!TrayIconService.TryParseHotKey(formatted, out _, out _))
        {
            formatted = raw.Trim();
        }

        // Esc is handled first by KillSwitchService (double-tap Esc and Ctrl+Shift+Esc stop Navigator).
        if (vk == NativeMethods.VK_ESCAPE)
        {
            error = $"{formatted} uses Esc, which is reserved for stopping Navigator. Choose another shortcut for {label}.";
            return false;
        }

        // KillSwitchService checks Ctrl+Shift+Y / Ctrl+Shift+N regardless of extra modifiers while an approval card is up.
        bool hasCtrlAndShift = (mods & NativeMethods.MOD_CONTROL) != 0 && (mods & NativeMethods.MOD_SHIFT) != 0;
        if (hasCtrlAndShift && (vk == NativeMethods.VK_Y || vk == NativeMethods.VK_N))
        {
            error = $"{formatted} is reserved for Navigator's approval shortcuts (Ctrl+Shift with Y or N). Choose another shortcut for {label}.";
            return false;
        }

        // Reusing the Push to talk key (e.g. F9 + Ctrl+Alt+F9) would start a voice recording on every press.
        if (pushToTalkVk != 0 && vk == pushToTalkVk)
        {
            string pttLabel = UserFacingFormatter.FormatHotkeyForDisplay(pushToTalkHotkey);
            error = $"{label} can't use the same key as Push to talk ({pttLabel}).";
            return false;
        }

        canonical = formatted;
        return true;
    }

    private static string CanonicalizeChordSpec(string raw)
    {
        bool hasCtrl = false, hasAlt = false, hasShift = false, hasWin = false;
        string? mainKey = null;

        foreach (string rawPart in raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string lower = rawPart.ToLowerInvariant();
            switch (lower)
            {
                case "ctrl":
                case "control":
                    hasCtrl = true;
                    break;
                case "alt":
                    hasAlt = true;
                    break;
                case "shift":
                    hasShift = true;
                    break;
                case "win":
                case "windows":
                    hasWin = true;
                    break;
                case "space":
                case "spacebar":
                    mainKey = "Space";
                    break;
                case "esc":
                case "escape":
                    mainKey = "Esc";
                    break;
                default:
                    if (rawPart.Length == 1 && char.IsDigit(rawPart[0]))
                    {
                        mainKey = rawPart;
                    }
                    else if (!int.TryParse(rawPart, out _)
                             && Enum.TryParse<Key>(rawPart, ignoreCase: true, out Key parsedKey)
                             && Enum.IsDefined(parsedKey)
                             && parsedKey != Key.None)
                    {
                        mainKey = FormatKeyToken(parsedKey) ?? rawPart;
                    }
                    else
                    {
                        mainKey = rawPart.Length == 1 ? rawPart.ToUpperInvariant() : rawPart;
                    }
                    break;
            }
        }

        var parts = new List<string>(5);
        if (hasCtrl) parts.Add("Ctrl");
        if (hasAlt) parts.Add("Alt");
        if (hasShift) parts.Add("Shift");
        if (hasWin) parts.Add("Win");
        if (!string.IsNullOrWhiteSpace(mainKey)) parts.Add(mainKey);
        return string.Join('+', parts);
    }

    private static string? FormatKeyToken(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return key.ToString();
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((char)('0' + (key - Key.D0))).ToString();
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            return key.ToString();
        }

        return key switch
        {
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Return => "Enter",
            Key.Escape => "Escape",
            Key.Back => "Back",
            Key.Delete => "Delete",
            Key.Insert => "Insert",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Pause => "Pause",
            _ => key.ToString()
        };
    }

    private static bool MatchesPushToTalkOption(string optionValue, string candidate)
    {
        if (optionValue.Equals(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return KillSwitchService.TryResolveVirtualKey(optionValue, out uint optVk)
            && KillSwitchService.TryResolveVirtualKey(candidate, out uint candVk)
            && optVk == candVk;
    }
}
