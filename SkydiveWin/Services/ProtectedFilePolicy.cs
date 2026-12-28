namespace SkydiveWin.Services;

public enum ProtectedFileKind
{
    None,
    Settings,
    Ledger
}

/// <summary>
/// Prevents the agent from editing or tampering with Navigator's own settings files (user-settings.json,
/// appsettings.json) or usage ledger (usage-ledger.jsonl) via GUI editors, Open/Save dialogs, or PowerShell.
/// Unlike command-surface prompts, there is no approval option: the agent never has a legitimate reason to
/// raise its own spend limits or erase its own usage history.
/// </summary>
public static class ProtectedFilePolicy
{
    private static readonly string[] SettingsTokens =
    [
        "user-settings.json",
        "appsettings.json"
    ];

    private static readonly string[] LedgerTokens =
    [
        "usage-ledger.jsonl"
    ];

    /// <summary>
    /// Classifies whether a window title, focused element name, typed text, or command targets Navigator's
    /// settings file or usage ledger.
    /// </summary>
    public static ProtectedFileKind ClassifyWindowOrElement(string? windowTitle, string? focusedElementName = null)
    {
        ProtectedFileKind kind = ClassifyText(windowTitle);
        if (kind != ProtectedFileKind.None)
        {
            return kind;
        }

        return ClassifyText(focusedElementName);
    }

    public static ProtectedFileKind ClassifyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ProtectedFileKind.None;
        }

        string lower = text.Trim().ToLowerInvariant();
        foreach (string token in SettingsTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return ProtectedFileKind.Settings;
            }
        }

        foreach (string token in LedgerTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return ProtectedFileKind.Ledger;
            }
        }

        return ProtectedFileKind.None;
    }

    /// <summary>True when a key press could edit, paste into, or save a protected file open in an editor.</summary>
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

        string norm = keyCombo.Trim().ToLowerInvariant().Replace(" ", string.Empty);
        return norm is "ctrl+s" or "control+s"
            or "ctrl+shift+s" or "control+shift+s"
            or "ctrl+x" or "control+x"
            or "ctrl+z" or "control+z"
            or "ctrl+y" or "control+y"
            or "ctrl+h" or "control+h"
            or "backspace" or "back"
            or "delete" or "del"
            or "enter" or "return"
            or "shift+insert";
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
