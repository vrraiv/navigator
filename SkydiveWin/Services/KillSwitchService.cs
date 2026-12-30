using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Global low-level keyboard hook (WH_KEYBOARD_LL) watching for:
/// 1) Ctrl + Shift + Esc (kill-switch)
/// 2) Double-tap Esc within 450ms (kill-switch)
/// 3) Push-to-Talk hotkey hold/release (configurable, default RightAlt)
/// Immediately cancels the active CancellationTokenSource and raises Triggered on kill-switch.
/// Ignores synthetic (LLKHF_INJECTED) keystrokes so agent-injected keys do not self-trigger.
/// </summary>
public sealed class KillSwitchService : IDisposable
{
    private const long DoubleTapWindowMs = 450;

    private readonly NativeMethods.LowLevelKeyboardProc _hookCallback;
    private readonly object _sync = new();
    private int _pushToTalkVk;
    private int _clearAnnotationsModifiers;
    private int _clearAnnotationsVk;
    private IntPtr _hookId = IntPtr.Zero;
    private CancellationTokenSource? _activeCts;
    private long _lastEscapeTickMs;
    private int _pushToTalkHeld;
    private int _approvalListening;
    private int _pinnedAnnotationsActive;
    private Func<IntPtr, bool>? _skipClearAnnotationsPredicate;
    private bool _disposed;

    public event Action<string>? Triggered;
    public event Action? PushToTalkPressed;
    public event Action? PushToTalkReleased;
    public event Action<bool>? ApprovalDecisionKeyPressed;
    public event Action? ClearAnnotationsKeyPressed;
    public event Action<int, bool>? ScrollKeyPressed;

    public bool IsHookInstalled => _hookId != IntPtr.Zero;
    public uint PushToTalkVirtualKey => (uint)Volatile.Read(ref _pushToTalkVk);
    public uint ClearAnnotationsModifiers => (uint)Volatile.Read(ref _clearAnnotationsModifiers);
    public uint ClearAnnotationsVirtualKey => (uint)Volatile.Read(ref _clearAnnotationsVk);

    private bool HasActiveCancellationSource
    {
        get
        {
            lock (_sync)
            {
                return _activeCts is not null;
            }
        }
    }

    public void SetApprovalListening(bool active)
    {
        Interlocked.Exchange(ref _approvalListening, active ? 1 : 0);
    }

    public void SetPinnedAnnotationsActive(bool active)
    {
        Interlocked.Exchange(ref _pinnedAnnotationsActive, active ? 1 : 0);
    }

    public void SetSkipClearAnnotationsWindowPredicate(Func<IntPtr, bool>? predicate)
    {
        Volatile.Write(ref _skipClearAnnotationsPredicate, predicate);
    }

    public void ResetEscapeDoubleTap()
    {
        Interlocked.Exchange(ref _lastEscapeTickMs, 0);
    }

    public void SetPushToTalkHotkey(string? pushToTalkHotkey)
    {
        Interlocked.Exchange(ref _pushToTalkHeld, 0);
        Volatile.Write(ref _pushToTalkVk, (int)ResolveVirtualKey(pushToTalkHotkey));
    }

    public bool SetClearAnnotationsHotkey(string? clearAnnotationsHotkey)
    {
        if (TrayIconService.TryParseHotKey(clearAnnotationsHotkey, out uint mods, out uint vk))
        {
            Volatile.Write(ref _clearAnnotationsModifiers, (int)mods);
            Volatile.Write(ref _clearAnnotationsVk, (int)vk);
            return true;
        }

        Volatile.Write(ref _clearAnnotationsModifiers, (int)(NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT));
        Volatile.Write(ref _clearAnnotationsVk, NativeMethods.VK_C);
        return false;
    }

    public KillSwitchService(string? pushToTalkHotkey = null, string? clearAnnotationsHotkey = null)
    {
        // Keep a rooted delegate reference so GC never collects the unmanaged hook callback.
        _hookCallback = HookCallback;
        _pushToTalkVk = (int)ResolveVirtualKey(pushToTalkHotkey);
        SetClearAnnotationsHotkey(clearAnnotationsHotkey);
    }

    public void Install()
    {
        if (_hookId != IntPtr.Zero)
        {
            return;
        }

        using var currentProcess = Process.GetCurrentProcess();
        using var currentModule = currentProcess.MainModule;
        IntPtr moduleHandle = NativeMethods.GetModuleHandle(currentModule?.ModuleName);

        _hookId = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL,
            _hookCallback,
            moduleHandle,
            0);
    }

    public void AttachCancellationSource(CancellationTokenSource? cts)
    {
        lock (_sync)
        {
            _activeCts = cts;
        }
    }

    public void TriggerManual(string reason = "Manual stop")
    {
        FireKillSwitch(reason);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isKeyDown = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            bool isKeyUp = msg is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

                // Only respond to physical hardware key presses for kill-switch, approvals, clear-all, and PTT
                // so agent-injected SendInput keystrokes can never self-approve or stop a run.
                // Exception: injected PageUp / PageDown (e.g., Navigator's own press_key or touchpad/macro drivers)
                // still scroll the foreground window and should fade its pinned marks cleanly.
                bool isInjected = (info.flags & NativeMethods.LLKHF_INJECTED) != 0;
                if (isInjected)
                {
                    if (isKeyDown)
                    {
                        bool altDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                        if (ShouldEmitScrollKey(
                                info.vkCode,
                                isKeyDown: true,
                                isInjected: true,
                                pinnedAnnotationsActive: Volatile.Read(ref _pinnedAnnotationsActive) == 1,
                                altDown: altDown,
                                pushToTalkVk: (uint)Volatile.Read(ref _pushToTalkVk)))
                        {
                            DispatchScrollKeyEvent(ScrollKeyPressed, (int)info.vkCode, altDown: false);
                        }
                    }
                }
                else
                {
                    if (isKeyDown && info.vkCode == NativeMethods.VK_ESCAPE)
                    {
                        bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                        bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;

                        if (ctrlDown && shiftDown)
                        {
                            _lastEscapeTickMs = 0;
                            if (HasActiveCancellationSource)
                            {
                                FireKillSwitch("Ctrl+Shift+Esc kill-switch");
                                // Swallow Ctrl+Shift+Esc only while a run/voice operation is active so Task Manager still works when idle.
                                return new IntPtr(1);
                            }
                        }
                        else
                        {
                            long now = Environment.TickCount64;
                            long delta = now - _lastEscapeTickMs;
                            if (_lastEscapeTickMs > 0 && delta is > 25 and <= DoubleTapWindowMs)
                            {
                                _lastEscapeTickMs = 0;
                                FireKillSwitch("Double-tap Esc kill-switch");
                            }
                            else
                            {
                                _lastEscapeTickMs = now;
                            }
                        }
                    }
                    else if (isKeyDown
                             && Volatile.Read(ref _approvalListening) == 1
                             && (info.vkCode == NativeMethods.VK_Y || info.vkCode == NativeMethods.VK_N))
                    {
                        bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                        bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                        if (ctrlDown && shiftDown)
                        {
                            bool approved = info.vkCode == NativeMethods.VK_Y;
                            DispatchApprovalEvent(ApprovalDecisionKeyPressed, approved);
                            // Swallow consumed approval chord so it never leaks to the foreground app.
                            return new IntPtr(1);
                        }
                    }
                    else
                    {
                        if (isKeyDown
                            && Volatile.Read(ref _pinnedAnnotationsActive) == 1
                            && info.vkCode == (uint)Volatile.Read(ref _clearAnnotationsVk))
                        {
                            uint requiredMods = (uint)Volatile.Read(ref _clearAnnotationsModifiers);
                            bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                            bool altDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                            bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                            bool winDown = ((NativeMethods.GetAsyncKeyState(0x5B) & 0x8000) != 0)
                                        || ((NativeMethods.GetAsyncKeyState(0x5C) & 0x8000) != 0);

                            bool needCtrl = (requiredMods & NativeMethods.MOD_CONTROL) != 0;
                            bool needAlt = (requiredMods & NativeMethods.MOD_ALT) != 0;
                            bool needShift = (requiredMods & NativeMethods.MOD_SHIFT) != 0;
                            bool needWin = (requiredMods & NativeMethods.MOD_WIN) != 0;

                            if (requiredMods != 0
                                && ctrlDown == needCtrl
                                && altDown == needAlt
                                && shiftDown == needShift
                                && winDown == needWin)
                            {
                                var skipPredicate = Volatile.Read(ref _skipClearAnnotationsPredicate);
                                IntPtr fgHwnd = skipPredicate is not null ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;
                                if (skipPredicate is null || !skipPredicate(fgHwnd))
                                {
                                    DispatchPushToTalkEvent(ClearAnnotationsKeyPressed);
                                    // Swallow the clear-overlays chord only while pinned annotations exist and an interactive widget isn't focused.
                                    return new IntPtr(1);
                                }
                            }
                        }

                        // Fall through when the clear shortcut's modifiers did not match (e.g. ClearAnnotations = Ctrl+Shift+PageDown
                        // while the user presses bare PageDown to scroll).
                        uint pttVk = (uint)Volatile.Read(ref _pushToTalkVk);
                        if (isKeyDown)
                        {
                            bool altDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                            if (ShouldEmitScrollKey(
                                    info.vkCode,
                                    isKeyDown: true,
                                    isInjected: false,
                                    pinnedAnnotationsActive: Volatile.Read(ref _pinnedAnnotationsActive) == 1,
                                    altDown: altDown,
                                    pushToTalkVk: pttVk))
                            {
                                DispatchScrollKeyEvent(ScrollKeyPressed, (int)info.vkCode, altDown: false);
                            }
                        }

                        if (pttVk != 0 && info.vkCode == pttVk)
                        {
                            if (isKeyDown)
                            {
                                if (Interlocked.CompareExchange(ref _pushToTalkHeld, 1, 0) == 0)
                                {
                                    DispatchPushToTalkEvent(PushToTalkPressed);
                                }
                            }
                            else if (isKeyUp)
                            {
                                if (Interlocked.Exchange(ref _pushToTalkHeld, 0) == 1)
                                {
                                    DispatchPushToTalkEvent(PushToTalkReleased);
                                }
                            }
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void FireKillSwitch(string reason)
    {
        CancellationTokenSource? ctsToCancel;
        lock (_sync)
        {
            ctsToCancel = _activeCts;
        }

        var handler = Triggered;

        // Dispatch both CTS cancellation and event off the critical WH_KEYBOARD_LL hook callback thread
        // so synchronous cancellation continuations can never stall the hook and cause Windows to drop it.
        if (ctsToCancel is not null || handler is not null)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var (cts, cb, r) = ((CancellationTokenSource?, Action<string>?, string))state!;
                if (cts is not null && !cts.IsCancellationRequested)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed after run completion.
                    }
                }

                cb?.Invoke(r);
            }, (ctsToCancel, handler, reason));
        }
    }

    private static void DispatchPushToTalkEvent(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            ((Action)state!)();
        }, handler);
    }

    private static void DispatchApprovalEvent(Action<bool>? handler, bool approved)
    {
        if (handler is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var (cb, val) = ((Action<bool>, bool))state!;
            cb(val);
        }, (handler, approved));
    }

    private static void DispatchScrollKeyEvent(Action<int, bool>? handler, int vkCode, bool altDown)
    {
        if (handler is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var (cb, vk, alt) = ((Action<int, bool>, int, bool))state!;
            try
            {
                cb(vk, alt);
            }
            catch
            {
                // Ignore listener errors from hook dispatch.
            }
        }, (handler, vkCode, altDown));
    }

    public static bool ShouldEmitScrollKey(
        uint vkCode,
        bool isKeyDown,
        bool isInjected,
        bool pinnedAnnotationsActive,
        bool altDown,
        uint pushToTalkVk)
    {
        if (!isKeyDown || !pinnedAnnotationsActive || altDown)
        {
            return false;
        }

        if (vkCode != NativeMethods.VK_PRIOR && vkCode != NativeMethods.VK_NEXT)
        {
            return false;
        }

        if (!isInjected && pushToTalkVk != 0 && vkCode == pushToTalkVk)
        {
            return false;
        }

        return true;
    }

    public static bool TryResolveVirtualKey(string? hotkeyName, out uint vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(hotkeyName))
        {
            return false;
        }

        string trimmed = hotkeyName.Trim();
        if (trimmed.Contains('+', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = trimmed
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();

        switch (normalized)
        {
            case "RIGHTALT":
            case "RALT":
            case "RMENU":
            case "ALTGR":
                vk = NativeMethods.VK_RMENU;
                return true;
            case "LEFTALT":
            case "LALT":
            case "LMENU":
                vk = NativeMethods.VK_LMENU;
                return true;
            case "RIGHTCTRL":
            case "RIGHTCONTROL":
            case "RCTRL":
            case "RCONTROL":
                vk = NativeMethods.VK_RCONTROL;
                return true;
            case "LEFTCTRL":
            case "LEFTCONTROL":
            case "LCTRL":
            case "LCONTROL":
                vk = NativeMethods.VK_LCONTROL;
                return true;
            case "RIGHTSHIFT":
            case "RSHIFT":
                vk = NativeMethods.VK_RSHIFT;
                return true;
            case "LEFTSHIFT":
            case "LSHIFT":
                vk = NativeMethods.VK_LSHIFT;
                return true;
            case "CAPSLOCK":
            case "CAPITAL":
                vk = 0x14;
                return true;
            case "SCROLLLOCK":
            case "SCROLL":
                vk = 0x91;
                return true;
            case "PAUSE":
                vk = 0x13;
                return true;
            case "INSERT":
            case "INS":
                vk = 0x2D;
                return true;
            case "SPACE":
            case "SPACEBAR":
                vk = 0x20;
                return true;
            case "BACKTICK":
            case "GRAVE":
            case "TILDE":
            case "OEM3":
            case "OEMTILDE":
                vk = 0xC0;
                return true;
        }

        if (trimmed.Length == 1 && char.IsDigit(trimmed[0]))
        {
            Key digitKey = Key.D0 + (trimmed[0] - '0');
            vk = (uint)KeyInterop.VirtualKeyFromKey(digitKey);
            return vk > 0;
        }

        if (!int.TryParse(trimmed, out _)
            && Enum.TryParse<Key>(trimmed, ignoreCase: true, out var wpfKey)
            && Enum.IsDefined(wpfKey)
            && wpfKey != Key.None)
        {
            int parsed = KeyInterop.VirtualKeyFromKey(wpfKey);
            if (parsed > 0)
            {
                vk = (uint)parsed;
                return true;
            }
        }

        return false;
    }

    private static uint ResolveVirtualKey(string? hotkeyName) =>
        TryResolveVirtualKey(hotkeyName, out uint vk) ? vk : (uint)NativeMethods.VK_RMENU;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
