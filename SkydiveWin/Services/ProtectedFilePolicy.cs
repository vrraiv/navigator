namespace SkydiveWin.Services;

public enum ProtectedFileKind
{
    None,
    Settings,
    Ledger
}

/// <summary>
/// Prevents the agent from editing or tampering with Navigator's own settings files (user-settings.json and the
/// installed Navigator appsettings.json) or usage ledger (usage-ledger.jsonl) via GUI editors, Open/Save dialogs,
/// or PowerShell. Never blocks unrelated projects' appsettings.json or ordinary chat/document text that merely
/// mentions these filenames.
/// </summary>
public static class ProtectedFilePolicy
{
    private const string DialogWindowClass = "#32770";

    private static readonly string[] SettingsFileTokens =
    [
        "user-settings.json"
    ];

    private static readonly string[] InstalledSettingsPathFragments =
    [
        @"\appdata\local\navigator\app\appsettings.json",
        @"/appdata/local/navigator/app/appsettings.json",
        @"\navigator\app\appsettings.json",
        @"/navigator/app/appsettings.json"
    ];

    private static readonly string[] LedgerFileTokens =
    [
        "usage-ledger.jsonl"
    ];

    private static readonly HashSet<string> ModifyingNormalizedChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ctrl+s",
        "ctrl+shift+s",
        "ctrl+v",
        "ctrl+x",
        "ctrl+z",
        "ctrl+y",
        "ctrl+h",
        "shift+insert",
        "backspace",
        "ctrl+backspace",
        "shift+backspace",
        "delete",
        "ctrl+delete",
        "shift+delete",
        "enter",
        "ctrl+enter",
        "shift+enter"
    };

    /// <summary>
    /// Classifies whether typing <paramref name="typedText"/> into the given live window/control targets
    /// Navigator's settings or ledger. Window titles and focused element names are always checked; typed text is
    /// checked only when the active control looks like a file-picker/path input (Open/Save dialogs, File name,
    /// Quick Open) so mentioning "user-settings.json" in chat or documentation is never blocked.
    /// </summary>
    public static ProtectedFileKind ClassifyInput(
        string? windowClass,
        string? windowTitle,
        string? focusedElementName,
        string? typedText)
    {
        ProtectedFileKind byWindow = ClassifyWindowOrElement(windowTitle, focusedElementName);
        if (byWindow != ProtectedFileKind.None)
        {
            return byWindow;
        }

        if (IsFilePathInputSurface(windowClass, windowTitle, focusedElementName))
        {
            return ClassifyText(typedText);
        }

        return ProtectedFileKind.None;
    }

    public static ProtectedFileKind ClassifyWindowOrElement(string? windowTitle, string? focusedElementName = null)
    {
        ProtectedFileKind kind = ClassifyText(windowTitle);
        if (kind != ProtectedFileKind.None)
        {
            return kind;
        }

        return ClassifyText(focusedElementName);
    }

    /// <summary>
    /// Matches Navigator's unique filenames (user-settings.json, usage-ledger.jsonl) or the resolved installed
    /// Navigator appsettings.json path. Deliberately ignores bare "appsettings.json" so other .NET projects work normally.
    /// </summary>
    public static ProtectedFileKind ClassifyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ProtectedFileKind.None;
        }

        string lower = text.Trim().ToLowerInvariant();
        foreach (string token in SettingsFileTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return ProtectedFileKind.Settings;
            }
        }

        foreach (string fragment in InstalledSettingsPathFragments)
        {
            if (lower.Contains(fragment, StringComparison.Ordinal))
            {
                return ProtectedFileKind.Settings;
            }
        }

        foreach (string token in LedgerFileTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return ProtectedFileKind.Ledger;
            }
        }

        return ProtectedFileKind.None;
    }

    /// <summary>
    /// True when the active window or focused control is a file-open/save/path dialog where typing a filename
    /// would open or overwrite a protected file.
    /// </summary>
    public static bool IsFilePathInputSurface(string? windowClass, string? windowTitle, string? focusedElementName)
    {
        if (!string.IsNullOrWhiteSpace(windowClass)
            && windowClass.Trim().Equals(DialogWindowClass, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string title = (windowTitle ?? string.Empty).Trim();
        if (title.Equals("Open", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Save", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Save As", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Open ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Save ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string focused = (focusedElementName ?? string.Empty).Trim();
        return focused.Contains("file name", StringComparison.OrdinalIgnoreCase)
            || focused.Contains("filename", StringComparison.OrdinalIgnoreCase)
            || focused.Contains("quick open", StringComparison.OrdinalIgnoreCase)
            || focused.Contains("go to file", StringComparison.OrdinalIgnoreCase)
            || focused.Equals("address", StringComparison.OrdinalIgnoreCase)
            || focused.StartsWith("address:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a key press (normalized for modifier aliases/order) could edit, paste into, or save a file.</summary>
    public static bool KeyCanModifyFile(string? keyCombo)
    {
        if (string.IsNullOrWhiteSpace(keyCombo))
        {
            return false;
        }

        if (SensitiveFieldPolicy.KeyEntersText(keyCombo))
        {
            return true;
        }

        string normalized = CommandSurfacePolicy.NormalizeChord(keyCombo);
        return ModifyingNormalizedChords.Contains(normalized);
    }

    public static string RefusalMessage(ProtectedFileKind kind) => kind switch
    {
        ProtectedFileKind.Settings => "Navigator will not edit its own settings file. Change settings yourself instead.",
        ProtectedFileKind.Ledger => "Navigator will not edit or clear its own usage ledger.",
        _ => "Navigator will not edit its own configuration files."
    };

    public static string UserNote(ProtectedFileKind kind) => kind switch
    {
        ProtectedFileKind.Settings => "Skipped — Navigator can't edit its own settings file.",
        ProtectedFileKind.Ledger => "Skipped — Navigator can't edit its own usage ledger.",
        _ => "Skipped — protected Navigator file."
    };
}
