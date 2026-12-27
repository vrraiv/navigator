using System.Text.RegularExpressions;

namespace SkydiveWin.Services;

public enum SensitiveFieldKind
{
    None,
    Password,
    Payment
}

/// <summary>
/// Decides when a text field must never be typed into: password fields, and fields for card or bank details.
/// Navigator refuses these outright, with no approval card, and never shows or logs the text.
/// </summary>
public static partial class SensitiveFieldPolicy
{
    /// <summary>
    /// <paramref name="isPasswordField"/> is what UI Automation reports for the control and is the main signal.
    /// Labels come from the app or the model, so they can only add a refusal. They are matched as whole words:
    /// "PIN" matches, "Shipping address" and "Opinion" do not.
    /// </summary>
    public static SensitiveFieldKind Classify(bool isPasswordField, params string?[] labels)
    {
        if (isPasswordField)
        {
            return SensitiveFieldKind.Password;
        }

        foreach (string? label in labels)
        {
            if (string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            if (PasswordLabel().IsMatch(label))
            {
                return SensitiveFieldKind.Password;
            }

            if (PaymentLabel().IsMatch(label))
            {
                return SensitiveFieldKind.Payment;
            }
        }

        return SensitiveFieldKind.None;
    }

    // Keys that move, delete or dismiss but never insert a character. Any other key name is assumed to insert one,
    // so a name this list does not know ("period", "numpad5") is treated as text.
    private static readonly HashSet<string> NonTextKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "tab", "esc", "escape", "backspace", "back", "delete", "del", "insert", "ins",
        "home", "end", "pageup", "pgup", "page_up", "pagedown", "pgdn", "page_down",
        "up", "arrowup", "down", "arrowdown", "left", "arrowleft", "right", "arrowright",
        "capslock", "printscreen", "prtsc", "apps", "contextmenu"
    };

    /// <summary>
    /// True when a key press would put text into the focused field: a printable key, or a paste chord.
    /// Tab, Enter, arrows, Backspace, function keys and shortcuts such as Ctrl+L do not.
    /// </summary>
    public static bool KeyEntersText(string? keyCombo)
    {
        var parts = (keyCombo ?? string.Empty)
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToList();

        if ((keyCombo ?? string.Empty).Trim() is "+" or "++")
        {
            return true;
        }

        if (parts.Count == 0)
        {
            return false;
        }

        bool ctrl = parts.Any(p => p is "ctrl" or "control" or "lctrl" or "rctrl");
        bool alt = parts.Any(p => p is "alt" or "menu" or "lalt" or "ralt");
        bool win = parts.Any(p => p is "win" or "windows" or "lwin" or "meta" or "super" or "cmd");
        bool shift = parts.Any(p => p is "shift" or "lshift" or "rshift");
        var keys = parts.Where(p => p is not ("ctrl" or "control" or "lctrl" or "rctrl" or "alt" or "menu" or "lalt" or "ralt"
            or "win" or "windows" or "lwin" or "meta" or "super" or "cmd" or "shift" or "lshift" or "rshift")).ToList();
        if (keys.Count != 1)
        {
            return false;
        }

        string key = keys[0];

        // Paste: Ctrl+V, Ctrl+Shift+V, Shift+Insert
        if ((ctrl && !alt && !win && key == "v") || (shift && !ctrl && !alt && !win && key is "insert" or "ins"))
        {
            return true;
        }

        if (ctrl || alt || win)
        {
            return false;
        }

        bool functionKey = key.Length is 2 or 3 && key[0] == 'f' && key[1..].All(char.IsDigit);
        return !functionKey && !NonTextKeys.Contains(key);
    }

    /// <summary>What the user is told when a field is skipped: what happened, and that it is theirs to fill in.</summary>
    public static string UserNote(SensitiveFieldKind kind) => kind == SensitiveFieldKind.Payment
        ? "Skipped a card or bank details field \u2014 please fill that one in yourself."
        : "Skipped a password field \u2014 please type that one yourself.";

    public static string RefusalMessage(SensitiveFieldKind kind) => kind switch
    {
        SensitiveFieldKind.Password =>
            "Refused: this is a password field, and Navigator never types into password fields. Ask the user to type it themselves, then continue.",
        SensitiveFieldKind.Payment =>
            "Refused: this field is for card or bank details, and Navigator never types those. Ask the user to enter them themselves, then continue.",
        _ => string.Empty
    };

    [GeneratedRegex(@"\b(password|passcode|passphrase|pin)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordLabel();

    [GeneratedRegex(
        @"\b(card number|credit card|debit card|cvv|cvv2|cvc|security code|iban|routing number|account number|sort code|ssn|social security number)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentLabel();
}
