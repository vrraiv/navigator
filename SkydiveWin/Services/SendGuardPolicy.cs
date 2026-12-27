namespace SkydiveWin.Services;

/// <summary>Where a message would be sent, in the user's terms.</summary>
public sealed record MessagingPlace(string AppName, string? SiteName, string? PageTitle);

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

    // What each browser title marker suggests the page is. Used only to explain why Navigator is asking.
    private static readonly Dictionary<string, string> SiteNamesByMarker = new(StringComparer.Ordinal)
    {
        ["gmail"] = "Gmail", ["inbox -"] = "a mail inbox", ["mail -"] = "a mail inbox", ["outlook"] = "Outlook",
        ["proton mail"] = "Proton Mail", ["yahoo mail"] = "Yahoo Mail", ["slack"] = "Slack", ["discord"] = "Discord",
        ["microsoft teams"] = "Teams", ["whatsapp"] = "WhatsApp", ["messenger"] = "Messenger",
        ["telegram web"] = "Telegram", ["linkedin messaging"] = "LinkedIn messages", ["messages for web"] = "Google Messages"
    };

    /// <summary>
    /// The same test as <see cref="IsMessagingContext"/>, described for the user. <c>AppName</c> is the program
    /// ("Slack", "Chrome"). In a browser, <c>SiteName</c> is what the page appears to be, and <c>PageTitle</c> is the
    /// title the page gives itself; a page controls both, so they are shown as detail and never as fact.
    /// </summary>
    public static bool TryDescribeMessagingContext(string? processName, string? windowTitle, out MessagingPlace place)
    {
        if (!TryMatchMessagingContext(processName, windowTitle, out string proc, out string title, out string? marker))
        {
            place = new MessagingPlace("this app", null, null);
            return false;
        }

        place = marker is null
            ? new MessagingPlace(UserFacingFormatter.FormatAppName(proc), SiteName: null, PageTitle: null)
            : new MessagingPlace(
                UserFacingFormatter.FormatAppName(proc),
                SiteNamesByMarker.GetValueOrDefault(marker, "a mail or chat page"),
                title);
        return true;
    }

    public static bool IsMessagingContext(string? processName, string? windowTitle, out string matchedContext)
    {
        if (!TryMatchMessagingContext(processName, windowTitle, out string proc, out string title, out string? marker))
        {
            matchedContext = string.Empty;
            return false;
        }

        matchedContext = marker is not null
            ? $"{proc} tab \"{title}\""
            : string.IsNullOrEmpty(title) ? proc : $"{proc} ({title})";
        return true;
    }

    /// <summary>
    /// The single test for "is this a mail or chat place". A native app matches by program name; a browser matches
    /// when its title carries a known marker, which is returned so that callers can say what the page looks like.
    /// </summary>
    private static bool TryMatchMessagingContext(
        string? processName,
        string? windowTitle,
        out string proc,
        out string title,
        out string? marker)
    {
        proc = (processName ?? string.Empty).Trim();
        if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            proc = proc[..^4];
        }

        title = (windowTitle ?? string.Empty).Trim();
        marker = null;

        if (!string.IsNullOrEmpty(proc) && NativeMessagingProcesses.Contains(proc))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(proc) && BrowserProcesses.Contains(proc) && !string.IsNullOrEmpty(title))
        {
            string lowerTitle = title.ToLowerInvariant();
            foreach (string candidate in BrowserMessagingTitleMarkers)
            {
                if (lowerTitle.Contains(candidate, StringComparison.Ordinal))
                {
                    marker = candidate;
                    return true;
                }
            }
        }

        return false;
    }
}
