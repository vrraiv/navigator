namespace SkydiveWin.Services;

/// <summary>
/// Process- and window-title-aware guard that detects when an Enter / Ctrl+Enter keystroke
/// would send a message or email inside a mail/chat application or browser mail/chat tab.
/// </summary>
public static class SendGuardPolicy
{
    private static readonly HashSet<string> NativeMessagingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook",
        "olk",
        "hxmail",
        "thunderbird",
        "slack",
        "teams",
        "ms-teams",
        "discord",
        "whatsapp",
        "telegram",
        "signal",
        "webex",
        "zoom",
        "mattermost",
        "element",
        "mailbird",
        "emclient"
    };

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "arc",
        "opera",
        "vivaldi",
        "waterfox"
    };

    private static readonly string[] BrowserMessagingTitleMarkers =
    [
        "gmail",
        "inbox -",
        "mail -",
        "outlook",
        "proton mail",
        "yahoo mail",
        "slack",
        "discord",
        "microsoft teams",
        "whatsapp",
        "messenger",
        "telegram web",
        "linkedin messaging",
        "messages for web"
    ];

    public static bool IsBrowserProcess(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && BrowserProcesses.Contains(processName.Trim());

    public static bool IsNativeMessagingProcess(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && NativeMessagingProcesses.Contains(processName.Trim());

    public static bool IsSendKeyCombo(string? keyCombo)
    {
        if (string.IsNullOrWhiteSpace(keyCombo))
        {
            return false;
        }

        string[] parts = keyCombo
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        bool hasEnter = false;
        bool hasS = false;
        bool hasCtrl = false;
        bool hasShift = false;
        bool hasAlt = false;
        bool hasWin = false;

        foreach (string part in parts)
        {
            string norm = part.ToLowerInvariant();
            switch (norm)
            {
                case "enter":
                case "return":
                    hasEnter = true;
                    break;
                case "s":
                    hasS = true;
                    break;
                case "shift":
                case "lshift":
                case "rshift":
                    hasShift = true;
                    break;
                case "alt":
                case "lalt":
                case "ralt":
                case "menu":
                    hasAlt = true;
                    break;
                case "win":
                case "windows":
                case "lwin":
                case "meta":
                    hasWin = true;
                    break;
                case "ctrl":
                case "control":
                case "lctrl":
                case "rctrl":
                    hasCtrl = true;
                    break;
                default:
                    // Combo includes another key; not a simple Enter / Ctrl+Enter / Alt+S send chord.
                    return false;
            }
        }

        // Bare Enter or Ctrl+Enter sends in chat/webmail; Alt+S sends in Outlook.
        // Shift+Enter inserts a newline; Alt+Enter opens Properties; Win+Enter opens Narrator.
        if (hasEnter && !hasS && !hasShift && !hasAlt && !hasWin)
        {
            return true;
        }

        return hasS && hasAlt && !hasEnter && !hasCtrl && !hasShift && !hasWin;
    }

    public static bool TextContainsLineBreak(string? text) =>
        !string.IsNullOrEmpty(text) && (text.Contains('\n') || text.Contains('\r'));

    public static bool IsSendButtonClick(
        ForegroundUiContext uiContext,
        int modelX,
        int modelY,
        out string matchedButtonName)
    {
        if (uiContext.Elements is { Count: > 0 })
        {
            foreach (var el in uiContext.Elements)
            {
                if (modelX < el.X || modelX > el.X + el.Width || modelY < el.Y || modelY > el.Y + el.Height)
                {
                    continue;
                }

                string name = (el.Name ?? string.Empty).Trim();
                if (IsSendLabel(name))
                {
                    matchedButtonName = name;
                    return true;
                }
            }
        }

        matchedButtonName = string.Empty;
        return false;
    }

    public static bool IsSendLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        string lower = label.Trim().ToLowerInvariant();
        return lower is "send" or "post" or "reply" or "send message" or "send email" or "send now"
            || lower.StartsWith("send ", StringComparison.Ordinal)
            || lower.StartsWith("send(", StringComparison.Ordinal)
            || lower.StartsWith("post ", StringComparison.Ordinal)
            || lower.StartsWith("reply ", StringComparison.Ordinal);
    }

    public static bool IsMessagingContext(string? processName, string? windowTitle, out string matchedContext)
    {
        string proc = (processName ?? string.Empty).Trim();
        if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            proc = proc[..^4];
        }

        string title = (windowTitle ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(proc) && NativeMessagingProcesses.Contains(proc))
        {
            matchedContext = string.IsNullOrEmpty(title) ? proc : $"{proc} ({title})";
            return true;
        }

        if (!string.IsNullOrEmpty(proc) && BrowserProcesses.Contains(proc) && !string.IsNullOrEmpty(title))
        {
            string lowerTitle = title.ToLowerInvariant();
            foreach (string marker in BrowserMessagingTitleMarkers)
            {
                if (lowerTitle.Contains(marker, StringComparison.Ordinal))
                {
                    matchedContext = $"{proc} tab \"{title}\"";
                    return true;
                }
            }
        }

        matchedContext = string.Empty;
        return false;
    }
}
