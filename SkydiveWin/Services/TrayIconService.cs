using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;
using System.Windows.Interop;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIcon system-tray integration + WM_HOTKEY window toggle registration
/// attached to MainWindow's HWND message loop. Handles TaskbarCreated recovery after Explorer
/// restarts and grants proper foreground activation rights via WM_HOTKEY.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int ToggleHotKeyId = 0x51D1;
    private const int RegionHotKeyId = 0x51D2;
    private const uint CallbackMessage = NativeMethods.WM_APP + 0x42;

    private const nuint MenuToggleWindowId = 1001;
    private const nuint MenuSelectAreaId = 1002;
    private const nuint MenuToggleDryRunId = 1003;
    private const nuint MenuClearPinsId = 1004;
    private const nuint MenuStopWatchersId = 1006;
    private const nuint MenuSettingsId = 1007;
    private const nuint MenuExitId = 1005;
    private const uint MenuRoutineBaseId = 2000;
    private const int MaxTrayRoutineItems = 25;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _iconHandle;
    private uint _taskbarCreatedMsg;
    private string _lastTooltip = "Navigator";
    private bool _ownsIconHandle;
    private bool _installed;
    private bool _hotKeyRegistered;
    private bool _regionHotKeyRegistered;
    private bool _disposed;

    public event Action? ToggleWindowRequested;
    public event Action? RegionSelectRequested;
    public event Action? ToggleDryRunRequested;
    public event Action? ClearPinsRequested;
    public event Action? StopWatchersRequested;
    public event Action<SavedRoutine>? RoutineRunRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public Func<bool>? IsWindowVisibleProvider { get; set; }
    public Func<bool>? IsDryRunEnabledProvider { get; set; }
    public Func<int>? PinnedCountProvider { get; set; }
    public Func<int>? ActiveWatcherCountProvider { get; set; }
    public Func<IReadOnlyList<SavedRoutine>>? RoutinesProvider { get; set; }

    public void Attach(IntPtr hwnd, string tooltip = "Navigator Desktop Agent")
    {
        if (_disposed || _installed || hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwnd = hwnd;
        _lastTooltip = TruncateTip(tooltip);
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        _iconHandle = LoadProcessIcon(out _ownsIconHandle);
        _installed = AddTrayIcon();
    }

    /// <summary>
    /// Registers a configurable system hotkey (e.g. "Ctrl+Alt+Space") using Win32 RegisterHotKey
    /// so WM_HOTKEY grants real foreground activation permission and avoids stealing chords owned by other apps.
    /// </summary>
    public bool RegisterToggleHotkey(string? hotkeySpec)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (_hotKeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, ToggleHotKeyId);
            _hotKeyRegistered = false;
        }

        if (!TryParseHotKey(hotkeySpec, out uint modifiers, out uint vk))
        {
            return false;
        }

        _hotKeyRegistered = NativeMethods.RegisterHotKey(
            _hwnd,
            ToggleHotKeyId,
            modifiers | NativeMethods.MOD_NOREPEAT,
            vk);
        return _hotKeyRegistered;
    }

    public bool RegisterRegionSelectHotkey(string? hotkeySpec)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (_regionHotKeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, RegionHotKeyId);
            _regionHotKeyRegistered = false;
        }

        if (!TryParseHotKey(hotkeySpec, out uint modifiers, out uint vk))
        {
            return false;
        }

        _regionHotKeyRegistered = NativeMethods.RegisterHotKey(
            _hwnd,
            RegionHotKeyId,
            modifiers | NativeMethods.MOD_NOREPEAT,
            vk);
        return _regionHotKeyRegistered;
    }

    /// <summary>
    /// Unregisters both system hotkeys before re-registering them so swapping Toggle and Region chords
    /// in a single Settings save never collides with Navigator's own previous registration.
    /// </summary>
    public void UnregisterSystemHotkeys()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_hotKeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, ToggleHotKeyId);
            _hotKeyRegistered = false;
        }

        if (_regionHotKeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, RegionHotKeyId);
            _regionHotKeyRegistered = false;
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_installed || _disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _lastTooltip = TruncateTip(tooltip);
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_TIP,
            szTip = _lastTooltip
        };

        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref data);
    }

    private bool AddTrayIcon()
    {
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _iconHandle,
            szTip = _lastTooltip
        };

        return NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == ToggleHotKeyId)
            {
                ToggleWindowRequested?.Invoke();
                handled = true;
                return IntPtr.Zero;
            }

            if (id == RegionHotKeyId)
            {
                RegionSelectRequested?.Invoke();
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            // Restore tray icon automatically if Windows Explorer restarts.
            _installed = AddTrayIcon();
            return IntPtr.Zero;
        }

        if (msg == (int)CallbackMessage)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == NativeMethods.WM_LBUTTONUP)
            {
                ToggleWindowRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == NativeMethods.WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        IntPtr menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        IntPtr routinesSubMenu = IntPtr.Zero;
        bool routinesSubMenuAttached = false;
        IReadOnlyList<SavedRoutine> routinesSnapshot = Array.Empty<SavedRoutine>();
        try
        {
            bool visible = IsWindowVisibleProvider?.Invoke() ?? true;
            bool dryRun = IsDryRunEnabledProvider?.Invoke() ?? false;
            int pinCount = PinnedCountProvider?.Invoke() ?? 0;
            int watcherCount = ActiveWatcherCountProvider?.Invoke() ?? 0;
            routinesSnapshot = RoutinesProvider?.Invoke() ?? Array.Empty<SavedRoutine>();

            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuToggleWindowId,
                visible ? "Hide Navigator" : "Show Navigator");
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuSelectAreaId,
                "Select Screen Area");
            if (routinesSnapshot.Count > 0)
            {
                routinesSubMenu = NativeMethods.CreatePopupMenu();
                if (routinesSubMenu != IntPtr.Zero)
                {
                    int limit = Math.Min(routinesSnapshot.Count, MaxTrayRoutineItems);
                    for (int i = 0; i < limit; i++)
                    {
                        string label = routinesSnapshot[i].Name.Replace("&", "&&", StringComparison.Ordinal);
                        NativeMethods.AppendMenu(routinesSubMenu, NativeMethods.MF_STRING, (nuint)(MenuRoutineBaseId + (uint)i), label);
                    }
                    routinesSubMenuAttached = NativeMethods.AppendMenu(menu, NativeMethods.MF_POPUP, (nuint)routinesSubMenu.ToInt64(), "Routines");
                }
            }
            if (pinCount > 0)
            {
                NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuClearPinsId,
                    $"Clear Pinned Highlights ({pinCount})");
            }
            if (watcherCount > 0)
            {
                NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuStopWatchersId,
                    $"Stop Screen Watchers ({watcherCount})");
            }
            NativeMethods.AppendMenu(
                menu,
                NativeMethods.MF_STRING | (dryRun ? NativeMethods.MF_CHECKED : 0),
                MenuToggleDryRunId,
                "Preview Only");
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuSettingsId, "Settings...");
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, MenuExitId, "Exit Navigator");

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwnd);
            uint selected = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TPM_RIGHTALIGN | NativeMethods.TPM_BOTTOMALIGN | NativeMethods.TPM_RETURNCMD,
                pt.X,
                pt.Y,
                0,
                _hwnd,
                IntPtr.Zero);

            // Per Win32 TrackPopupMenu docs, post WM_NULL so the menu dismisses cleanly on subsequent opens.
            NativeMethods.PostMessage(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (selected == (uint)MenuToggleWindowId)
            {
                ToggleWindowRequested?.Invoke();
            }
            else if (selected == (uint)MenuSelectAreaId)
            {
                RegionSelectRequested?.Invoke();
            }
            else if (selected == (uint)MenuClearPinsId)
            {
                ClearPinsRequested?.Invoke();
            }
            else if (selected == (uint)MenuStopWatchersId)
            {
                StopWatchersRequested?.Invoke();
            }
            else if (selected == (uint)MenuToggleDryRunId)
            {
                ToggleDryRunRequested?.Invoke();
            }
            else if (selected == (uint)MenuSettingsId)
            {
                SettingsRequested?.Invoke();
            }
            else if (selected == (uint)MenuExitId)
            {
                ExitRequested?.Invoke();
            }
            else if (selected >= MenuRoutineBaseId && selected < MenuRoutineBaseId + (uint)routinesSnapshot.Count)
            {
                int idx = (int)(selected - MenuRoutineBaseId);
                RoutineRunRequested?.Invoke(routinesSnapshot[idx]);
            }
        }
        finally
        {
            if (routinesSubMenu != IntPtr.Zero && !routinesSubMenuAttached)
            {
                NativeMethods.DestroyMenu(routinesSubMenu);
            }
            NativeMethods.DestroyMenu(menu);
        }
    }

    private static readonly string[] DefaultToggleHotkeyFallbacks =
    [
        "Ctrl+Alt+N",
        "Ctrl+Alt+G",
        "Ctrl+Alt+K"
    ];

    /// <summary>
    /// Returns the preferred toggle hotkey followed by non-conflicting fallback chords (deduplicated).
    /// </summary>
    public static IReadOnlyList<string> GetToggleHotkeyCandidates(string? configuredHotkey)
    {
        var list = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(configuredHotkey))
        {
            string trimmed = configuredHotkey.Trim();
            if (seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        foreach (string fb in DefaultToggleHotkeyFallbacks)
        {
            if (seen.Add(fb))
            {
                list.Add(fb);
            }
        }

        return list;
    }

    public static bool TryParseHotKey(string? spec, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            string norm = part.ToLowerInvariant();
            switch (norm)
            {
                case "ctrl":
                case "control":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    break;
                case "alt":
                    modifiers |= NativeMethods.MOD_ALT;
                    break;
                case "shift":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    break;
                case "win":
                case "windows":
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                case "space":
                case "spacebar":
                    vk = NativeMethods.VK_SPACE;
                    break;
                case "esc":
                case "escape":
                    vk = NativeMethods.VK_ESCAPE;
                    break;
                default:
                    if (part.Length == 1 && char.IsDigit(part[0]))
                    {
                        Key digitKey = Key.D0 + (part[0] - '0');
                        int parsedDigit = KeyInterop.VirtualKeyFromKey(digitKey);
                        if (parsedDigit > 0)
                        {
                            vk = (uint)parsedDigit;
                        }
                    }
                    else if (!int.TryParse(part, out _)
                             && Enum.TryParse<Key>(part, ignoreCase: true, out var wpfKey)
                             && Enum.IsDefined(wpfKey)
                             && wpfKey != Key.None)
                    {
                        int parsed = KeyInterop.VirtualKeyFromKey(wpfKey);
                        if (parsed > 0)
                        {
                            vk = (uint)parsed;
                        }
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }

        return modifiers != 0 && vk != 0;
    }

    private static IntPtr LoadProcessIcon(out bool ownsIcon)
    {
        try
        {
            string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var sb = new StringBuilder(exePath, 260);
                ushort iconIndex = 0;
                IntPtr hIcon = NativeMethods.ExtractAssociatedIcon(IntPtr.Zero, sb, ref iconIndex);
                if (hIcon != IntPtr.Zero)
                {
                    ownsIcon = true;
                    return hIcon;
                }
            }
        }
        catch
        {
            // Fall back to standard application icon below.
        }

        ownsIcon = false;
        return NativeMethods.LoadIcon(IntPtr.Zero, new IntPtr(NativeMethods.IDI_APPLICATION));
    }

    private static string TruncateTip(string tip) =>
        string.IsNullOrEmpty(tip) ? "Navigator" : tip.Length > 120 ? tip[..120] : tip;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hotKeyRegistered && _hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_hwnd, ToggleHotKeyId);
            _hotKeyRegistered = false;
        }

        if (_regionHotKeyRegistered && _hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_hwnd, RegionHotKeyId);
            _regionHotKeyRegistered = false;
        }

        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        if (_installed && _hwnd != IntPtr.Zero)
        {
            var data = new NativeMethods.NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = TrayIconId
            };
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref data);
            _installed = false;
        }

        if (_ownsIconHandle && _iconHandle != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }
    }
}
