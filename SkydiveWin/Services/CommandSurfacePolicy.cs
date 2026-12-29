namespace SkydiveWin.Services;

public enum CommandSurfaceKind
{
    None,
    Terminal,
    RunDialog,
    ElevatedWindow,
    Unidentified
}

/// <summary>What Windows reports about a top-level window. None of it comes from the page or app content.</summary>
public sealed record WindowProbeInfo(
    IntPtr RootHwnd,
    string ProcessName,
    string WindowClass,
    string Title,
    bool IsElevated,
    bool HasRunDialogControl,
    bool ProbeFailed = false,
    bool IsSelfProcess = false)
{
    /// <summary>No window at all.</summary>
    public static readonly WindowProbeInfo None = new(IntPtr.Zero, string.Empty, string.Empty, string.Empty, false, false);

    /// <summary>One of Navigator's own windows (for example the Settings window or main bar). Input here is always refused.</summary>
    public static WindowProbeInfo Self(IntPtr rootHwnd, string title = "") =>
        new(rootHwnd, "Navigator", string.Empty, title, false, false, ProbeFailed: false, IsSelfProcess: true);

    /// <summary>A window exists, but Windows would not say what it is. Treated as needing approval.</summary>
    public static WindowProbeInfo Unidentified(IntPtr rootHwnd) =>
        new(rootHwnd, string.Empty, string.Empty, string.Empty, false, false, ProbeFailed: true);
}

/// <summary>
/// <paramref name="DisplayName"/> is how the user would name the place ("Windows Terminal", "the Run box"), with no
/// program file names. <paramref name="Risk"/> is one sentence on why input there needs their OK.
/// </summary>
public sealed record CommandSurface(CommandSurfaceKind Kind, string DisplayName, string Risk = "")
{
    public static readonly CommandSurface None = new(CommandSurfaceKind.None, string.Empty);
    public bool IsCommandSurface => Kind != CommandSurfaceKind.None;
}

/// <summary>
/// Decides when keyboard or mouse input could run a command without going through run_powershell_mutate:
/// terminals, the Run dialog and windows running as administrator. Input there needs the user's approval.
/// Terminals are recognized from a list of known processes and window classes, so an unlisted one is not covered.
/// </summary>
public static class CommandSurfacePolicy
{
    /// <summary>Control ID of the command box in the Explorer Run dialog. Unlike the dialog title, it is not localized.</summary>
    public const int RunDialogComboBoxId = 12298;

    private const string DialogWindowClass = "#32770";

    private static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "wt", "openconsole", "conhost", "cmd", "powershell", "pwsh", "powershell_ise",
        "wsl", "wslhost", "bash", "sh", "zsh", "fish", "nu", "git-bash", "mintty", "alacritty", "wezterm",
        "wezterm-gui", "kitty", "hyper", "tabby", "terminus", "conemu", "conemu64", "conemuc", "conemuc64",
        "cmder", "putty", "kitty_portable", "mobaxterm", "securecrt", "ubuntu", "debian", "fluent-terminal"
    };

    private static readonly HashSet<string> TerminalWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PseudoConsoleWindow", "mintty",
        "VirtualConsoleClass", "PuTTY", "org.wezfurlong.wezterm"
    };

    /// <summary>Editors and IDEs with a built-in terminal pane, which only the focused element reveals.</summary>
    private static readonly HashSet<string> TerminalPaneHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders", "cursor", "windsurf", "devenv", "rider64", "idea64", "pycharm64", "webstorm64",
        "clion64", "goland64", "phpstorm64", "rustrover64", "datagrip64", "studio64", "zed", "positron", "rstudio"
    };

    /// <summary>
    /// Keys that cannot submit or paste anything, so they need no approval on a command surface.
    /// Everything else does: an allow-list, because consoles accept many ways to run or paste a line.
    /// </summary>
    private static readonly HashSet<string> FreeKeyChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "escape", "esc", "tab", "shift+tab", "up", "down", "left", "right", "home", "end",
        "pageup", "pagedown", "pgup", "pgdn", "backspace", "back", "delete", "del",
        "ctrl+c", "alt+tab", "alt+f4", "win", "win+d", "win+e", "win+m", "win+r", "win+s", "win+tab",
        "win+up", "win+down", "win+left", "win+right"
    };

    /// <summary>
    /// Builds probe info from raw facts. When Windows will not report the process name or its elevation, the window
    /// is marked unidentified, unless its class or Run dialog control already makes it a command surface.
    /// </summary>
    public static WindowProbeInfo FromFacts(
        IntPtr rootHwnd,
        string? processName,
        string windowClass,
        string title,
        bool? isElevated,
        bool hasRunDialogControl)
    {
        var info = new WindowProbeInfo(rootHwnd, processName ?? string.Empty, windowClass, title, isElevated == true, hasRunDialogControl);
        bool factsMissing = isElevated is null || string.IsNullOrWhiteSpace(processName);
        return factsMissing && !Classify(info).IsCommandSurface
            ? WindowProbeInfo.Unidentified(rootHwnd)
            : info;
    }

    /// <summary>
    /// Classifies a window from what Windows reports about it. <paramref name="focusedElementName"/> comes from the
    /// app, so it can only add a prompt (for example a terminal pane inside an editor), never remove one.
    /// </summary>
    public static CommandSurface Classify(WindowProbeInfo window, string? focusedElementName = null)
    {
        if (window.ProbeFailed)
        {
            return new CommandSurface(
                CommandSurfaceKind.Unidentified,
                "this window",
                "Navigator couldn't tell which app this window belongs to, so it's asking first.");
        }

        string process = NormalizeProcessName(window.ProcessName);

        if (window.HasRunDialogControl
            || (process == "explorer" && window.WindowClass == DialogWindowClass && window.Title.Trim().Equals("Run", StringComparison.OrdinalIgnoreCase)))
        {
            return new CommandSurface(CommandSurfaceKind.RunDialog, "the Run box", "Whatever is typed into the Run box runs as a command.");
        }

        if (TerminalProcesses.Contains(process) || TerminalWindowClasses.Contains(window.WindowClass))
        {
            return new CommandSurface(CommandSurfaceKind.Terminal, TerminalName(process), TerminalRisk);
        }

        if (LooksLikeTerminalPane(process, focusedElementName))
        {
            string host = UserFacingFormatter.FormatAppName(process);
            return new CommandSurface(
                CommandSurfaceKind.Terminal,
                TerminalPaneHosts.Contains(process) ? $"the terminal in {host}" : $"what looks like a terminal in {host}",
                TerminalRisk);
        }

        if (window.IsElevated)
        {
            string app = UserFacingFormatter.FormatAppName(process);
            return new CommandSurface(
                CommandSurfaceKind.ElevatedWindow,
                app,
                $"{char.ToUpperInvariant(app[0])}{app[1..]} is running as administrator, so input there can change system settings.");
        }

        return CommandSurface.None;
    }

    private const string TerminalRisk = "Text typed into a terminal can run as a command.";

    private static string TerminalName(string normalizedProcess) => normalizedProcess switch
    {
        "" or "conhost" or "openconsole" => "a terminal window",
        "wsl" or "wslhost" or "bash" or "sh" or "zsh" or "fish" or "nu" or "ubuntu" or "debian" => "a Linux terminal",
        _ => UserFacingFormatter.FormatAppName(normalizedProcess)
    };

    public static bool MayHostTerminalPane(string? processName) => TerminalPaneHosts.Contains(NormalizeProcessName(processName));

    /// <summary>
    /// A name-based guess, used only to add a prompt. In any app, a name that starts with "terminal" is taken as one,
    /// which also covers web shells in a browser. Inside editors the match is wider, because their panes are named
    /// in several ways ("Terminal 1, pwsh", "Developer PowerShell", "Debug Console").
    /// </summary>
    private static bool LooksLikeTerminalPane(string normalizedProcess, string? elementName)
    {
        if (string.IsNullOrWhiteSpace(elementName))
        {
            return false;
        }

        if (elementName.TrimStart().StartsWith("terminal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return TerminalPaneHosts.Contains(normalizedProcess)
            && (elementName.Contains("terminal", StringComparison.OrdinalIgnoreCase)
                || elementName.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                || elementName.Contains("console", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when a key press on a command surface must be approved first.</summary>
    public static bool KeyNeedsApproval(string? keyCombo) => !FreeKeyChords.Contains(NormalizeChord(keyCombo));

    /// <summary>True when a click on this surface must be approved first.</summary>
    public static bool ClickNeedsApproval(CommandSurface surface, string button) => surface.Kind switch
    {
        // Clicking OK runs whatever is in the box.
        CommandSurfaceKind.RunDialog => true,
        // Right-click pastes the clipboard into a console, and a pasted line break runs it.
        CommandSurfaceKind.Terminal or CommandSurfaceKind.Unidentified => button.Equals("right", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static string NormalizeProcessName(string? processName)
    {
        string name = (processName ?? string.Empty).Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^4].ToLowerInvariant()
            : name.ToLowerInvariant();
    }

    public static string NormalizeChord(string? keyCombo)
    {
        var parts = (keyCombo ?? string.Empty)
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant() switch
            {
                "control" or "lctrl" or "rctrl" or "lcontrol" or "rcontrol" => "ctrl",
                "lshift" or "rshift" => "shift",
                "menu" or "lalt" or "ralt" or "lmenu" or "rmenu" => "alt",
                "lwin" or "rwin" or "super" or "cmd" => "win",
                "back" => "backspace",
                "del" => "delete",
                "return" => "enter",
                "ins" => "insert",
                var other => other
            })
            .ToList();

        if (parts.Count == 0)
        {
            return string.Empty;
        }

        // Canonical modifier order, so "Shift+Ctrl+X" and "Ctrl+Shift+X" compare equal.
        string[] modifierOrder = ["ctrl", "alt", "shift", "win"];
        var keys = parts.Where(p => !modifierOrder.Contains(p)).ToList();
        if (keys.Count == 0)
        {
            return string.Join('+', modifierOrder.Where(parts.Contains));
        }

        return string.Join('+', modifierOrder.Where(parts.Contains).Concat(keys));
    }
}
