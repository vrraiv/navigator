using System.Text.RegularExpressions;

namespace SkydiveWin.Services;

/// <summary>
/// Translates internal errors, hotkeys, and agent events into calm, plain-English UI text
/// with zero exposed endpoints, HTTP codes, model IDs, or developer jargon.
/// Full diagnostic details remain in the disk log file.
/// </summary>
public static class UserFacingFormatter
{
    private static readonly Regex UrlRegex = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HttpStatusRegex = new(@"\bHTTP\s+(\d{3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string FormatHotkeyForDisplay(string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey))
        {
            return "Right Alt";
        }

        string trimmed = hotkey.Trim();
        return trimmed switch
        {
            "RightAlt" or "RAlt" or "RMenu" => "Right Alt",
            "LeftAlt" or "LAlt" or "LMenu" => "Left Alt",
            "RightCtrl" or "RCtrl" => "Right Ctrl",
            "LeftCtrl" or "LCtrl" => "Left Ctrl",
            "RightShift" or "RShift" => "Right Shift",
            "LeftShift" or "LShift" => "Left Shift",
            "CapsLock" => "Caps Lock",
            _ => trimmed
        };
    }

    private static readonly Dictionary<string, string> FriendlyAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox", ["brave"] = "Brave", ["opera"] = "Opera",
        ["vivaldi"] = "Vivaldi", ["arc"] = "Arc", ["waterfox"] = "Waterfox",
        ["code"] = "VS Code", ["code - insiders"] = "VS Code Insiders", ["cursor"] = "Cursor", ["windsurf"] = "Windsurf",
        ["devenv"] = "Visual Studio", ["rider64"] = "Rider", ["idea64"] = "IntelliJ IDEA", ["pycharm64"] = "PyCharm",
        ["webstorm64"] = "WebStorm", ["clion64"] = "CLion", ["goland64"] = "GoLand", ["rstudio"] = "RStudio", ["zed"] = "Zed",
        ["explorer"] = "File Explorer", ["notepad"] = "Notepad", ["regedit"] = "Registry Editor", ["taskmgr"] = "Task Manager",
        ["mmc"] = "a Windows management console", ["excel"] = "Excel", ["winword"] = "Word", ["powerpnt"] = "PowerPoint",
        ["outlook"] = "Outlook", ["olk"] = "Outlook", ["hxmail"] = "Mail", ["thunderbird"] = "Thunderbird",
        ["slack"] = "Slack", ["teams"] = "Teams", ["ms-teams"] = "Teams", ["discord"] = "Discord", ["whatsapp"] = "WhatsApp",
        ["telegram"] = "Telegram", ["signal"] = "Signal", ["zoom"] = "Zoom", ["webex"] = "Webex",
        ["windowsterminal"] = "Windows Terminal", ["wt"] = "Windows Terminal", ["cmd"] = "Command Prompt",
        ["powershell"] = "PowerShell", ["pwsh"] = "PowerShell", ["powershell_ise"] = "PowerShell ISE",
        ["putty"] = "PuTTY", ["mintty"] = "Git Bash", ["git-bash"] = "Git Bash", ["alacritty"] = "Alacritty",
        ["wezterm"] = "WezTerm", ["wezterm-gui"] = "WezTerm", ["conemu"] = "ConEmu", ["conemu64"] = "ConEmu"
    };

    /// <summary>
    /// Turns a program's file name into the name people call it by: "msedge" becomes "Edge". An unknown program
    /// keeps its own name with a capital letter, and a missing one becomes "this app". The window title is not used,
    /// because the app or a web page controls it.
    /// </summary>
    public static string FormatAppName(string? processName)
    {
        string name = (processName ?? string.Empty).Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (name.Length == 0)
        {
            return "this app";
        }

        return FriendlyAppNames.TryGetValue(name, out string? friendly)
            ? friendly
            : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Shows a key or shortcut the way a keyboard labels it: "ctrl+l" becomes "Ctrl+L" and "escape" becomes "Esc".
    /// The model writes key names in several spellings, so user-facing text never echoes them raw.
    /// </summary>
    public static string FormatKeyForDisplay(string? keyCombo)
    {
        string trimmed = (keyCombo ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "a key";
        }

        if (trimmed == "+")
        {
            return "+";
        }

        var parts = trimmed
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToLowerInvariant() switch
            {
                "ctrl" or "control" or "lctrl" or "rctrl" => "Ctrl",
                "alt" or "menu" or "lalt" or "ralt" => "Alt",
                "shift" or "lshift" or "rshift" => "Shift",
                "win" or "windows" or "lwin" or "meta" or "super" or "cmd" => "Win",
                "enter" or "return" => "Enter",
                "esc" or "escape" => "Esc",
                "space" or "spacebar" => "Space",
                "backspace" or "back" => "Backspace",
                "delete" or "del" => "Delete",
                "insert" or "ins" => "Insert",
                "pageup" or "pgup" or "page_up" => "Page Up",
                "pagedown" or "pgdn" or "page_down" => "Page Down",
                "up" or "arrowup" => "Up",
                "down" or "arrowdown" => "Down",
                "left" or "arrowleft" => "Left",
                "right" or "arrowright" => "Right",
                "capslock" => "Caps Lock",
                "printscreen" or "prtsc" => "Print Screen",
                "apps" or "contextmenu" => "Menu",
                var other => char.ToUpperInvariant(other[0]) + other[1..]
            })
            .ToList();

        if (trimmed.EndsWith("++", StringComparison.Ordinal))
        {
            parts.Add("+");
        }

        return parts.Count == 0 ? "a key" : string.Join('+', parts);
    }

    /// <summary>
    /// Describes a click for the on-screen label: "Clicking Save", "Right-clicking Save", "Ctrl+clicking Save".
    /// </summary>
    public static string DescribeClick(string? button, IReadOnlyList<string>? modifiers, string? targetLabel)
    {
        string verb = (button ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "double" => "double-clicking",
            "right" => "right-clicking",
            _ => "clicking"
        };

        string action = modifiers is { Count: > 0 }
            ? $"{string.Join('+', modifiers.Select(FormatKeyForDisplay))}+{verb}"
            : char.ToUpperInvariant(verb[0]) + verb[1..];

        string label = (targetLabel ?? string.Empty).Trim();
        return label.Length == 0 ? action : $"{action} {label}";
    }

    /// <summary>True when an approval card closed because its countdown ran out, not because the user chose.</summary>
    public static bool IsApprovalTimeout(string? decisionSource) =>
        decisionSource?.StartsWith("Timed out", StringComparison.OrdinalIgnoreCase) == true;

    public static string FormatError(Exception ex)
    {
        if (ex is DisplaySurfaceUnavailableException)
        {
            return "Screen is temporarily unavailable (locked or disconnected). Keep the desktop visible and try again.";
        }

        return SanitizeErrorMessage(ex.Message);
    }

    public static string SanitizeErrorMessage(string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return "Something went wrong. Please try again.";
        }

        string msg = rawMessage.Trim();

        // Parse explicit HTTP status codes first so 400 vs 401 vs 429 vs 5xx never misclassify or collide with timings like "1500ms".
        var httpMatch = HttpStatusRegex.Match(msg);
        if (httpMatch.Success && int.TryParse(httpMatch.Groups[1].Value, out int statusCode))
        {
            return statusCode switch
            {
                401 or 403 => "Your assistant key is missing or invalid. Check your configuration and try again.",
                429 => "The assistant is temporarily busy. Please wait a moment and try again.",
                529 or >= 500 => "The assistant service is temporarily unavailable. Please try again shortly.",
                >= 400 and < 500 => "The assistant couldn't process that request. Please try phrasing it differently.",
                _ => "Could not complete the request. Please try again."
            };
        }

        if (msg.Contains("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("authentication_error", StringComparison.OrdinalIgnoreCase))
        {
            return "Your assistant key is missing or invalid. Check your configuration and try again.";
        }

        if (msg.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase))
        {
            return "The assistant is temporarily busy. Please wait a moment and try again.";
        }

        if (msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return "The assistant service is temporarily unavailable. Please try again shortly.";
        }

        if (msg.Contains("UIPI", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("running as Administrator", StringComparison.OrdinalIgnoreCase))
        {
            return "This window requires administrator permissions. Restart Navigator as administrator to interact with it.";
        }

        if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("HttpClient", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not reach the assistant service. Check your internet connection and try again.";
        }

        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "The request took too long to respond. Please try again.";
        }

        if (msg.Contains("SendInput failed", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("CreateDIBSection", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("StretchBlt", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("BitBlt", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not interact with the current screen. Make sure the target window is visible and try again.";
        }

        // Strip any stray URLs or endpoints before returning a generic message.
        string stripped = UrlRegex.Replace(msg, string.Empty).Trim();
        if (stripped.Length > 180)
        {
            stripped = stripped[..177] + "...";
        }

        return string.IsNullOrWhiteSpace(stripped)
            ? "Something went wrong. Please try again."
            : stripped;
    }

    public static bool IsSensitiveInputLabel(string? labelOrRole)
    {
        if (string.IsNullOrWhiteSpace(labelOrRole))
        {
            return false;
        }

        string lower = labelOrRole.ToLowerInvariant();
        return lower.Contains("password", StringComparison.Ordinal)
            || lower.Contains("passcode", StringComparison.Ordinal)
            || lower.Contains("passphrase", StringComparison.Ordinal)
            || lower.Contains("pin", StringComparison.Ordinal)
            || lower.Contains("secret", StringComparison.Ordinal)
            || lower.Contains("api key", StringComparison.Ordinal);
    }

    public static string FormatFriendlyVoiceSetupNote(string rawVoiceLog)
    {
        if (string.IsNullOrWhiteSpace(rawVoiceLog))
        {
            return string.Empty;
        }

        if (rawVoiceLog.Contains("Downloading", StringComparison.OrdinalIgnoreCase))
        {
            return "Setting up voice recognition for the first time...";
        }

        if (rawVoiceLog.Contains("ready", StringComparison.OrdinalIgnoreCase)
            && rawVoiceLog.Contains("model", StringComparison.OrdinalIgnoreCase))
        {
            return "Voice recognition is ready.";
        }

        if (rawVoiceLog.Contains("too short", StringComparison.OrdinalIgnoreCase)
            || rawVoiceLog.Contains("quiet", StringComparison.OrdinalIgnoreCase))
        {
            return "Didn't catch that — hold the mic slightly longer and try again.";
        }

        return string.Empty;
    }
}
