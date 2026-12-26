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
    private readonly uint _pushToTalkVk;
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

    public bool IsHookInstalled => _hookId != IntPtr.Zero;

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

    public KillSwitchService(string? pushToTalkHotkey = null)
    {
        // Keep a rooted delegate reference so GC never collects the unmanaged hook callback.
        _hookCallback = HookCallback;
        _pushToTalkVk = ResolveVirtualKey(pushToTalkHotkey);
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

                // Only respond to physical hardware key presses, not our own SendInput keystrokes.
                bool isInjected = (info.flags & NativeMethods.LLKHF_INJECTED) != 0;
                if (!isInjected)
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
                    else if (isKeyDown
                             && Volatile.Read(ref _pinnedAnnotationsActive) == 1
                             && info.vkCode == NativeMethods.VK_C)
                    {
                        bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                        bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                        if (ctrlDown && shiftDown)
                        {
                            var skipPredicate = Volatile.Read(ref _skipClearAnnotationsPredicate);
                            IntPtr fgHwnd = skipPredicate is not null ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;
                            if (skipPredicate is null || !skipPredicate(fgHwnd))
                            {
                                DispatchPushToTalkEvent(ClearAnnotationsKeyPressed);
                                // Swallow Ctrl+Shift+C only while pinned annotations exist and an interactive widget isn't focused.
                                return new IntPtr(1);
                            }
                        }
                    }
                    else if (_pushToTalkVk != 0 && info.vkCode == _pushToTalkVk)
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

    private static uint ResolveVirtualKey(string? hotkeyName)
    {
        if (string.IsNullOrWhiteSpace(hotkeyName))
        {
            return NativeMethods.VK_RMENU;
        }

        string normalized = hotkeyName
            .Trim()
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
                return NativeMethods.VK_RMENU;
            case "LEFTALT":
            case "LALT":
            case "LMENU":
                return NativeMethods.VK_LMENU;
            case "RIGHTCTRL":
            case "RIGHTCONTROL":
            case "RCTRL":
            case "RCONTROL":
                return NativeMethods.VK_RCONTROL;
            case "LEFTCTRL":
            case "LEFTCONTROL":
            case "LCTRL":
            case "LCONTROL":
                return NativeMethods.VK_LCONTROL;
            case "RIGHTSHIFT":
            case "RSHIFT":
                return NativeMethods.VK_RSHIFT;
            case "LEFTSHIFT":
            case "LSHIFT":
                return NativeMethods.VK_LSHIFT;
            case "CAPSLOCK":
            case "CAPITAL":
                return 0x14;
            case "SCROLLLOCK":
            case "SCROLL":
                return 0x91;
            case "PAUSE":
                return 0x13;
            case "INSERT":
            case "INS":
                return 0x2D;
            case "SPACE":
            case "SPACEBAR":
                return 0x20;
            case "BACKTICK":
            case "GRAVE":
            case "TILDE":
            case "OEM3":
            case "OEMTILDE":
                return 0xC0;
        }

        if (Enum.TryParse<Key>(hotkeyName.Trim(), ignoreCase: true, out var wpfKey))
        {
            int vk = KeyInterop.VirtualKeyFromKey(wpfKey);
            if (vk > 0)
            {
                return (uint)vk;
            }
        }

        return NativeMethods.VK_RMENU;
    }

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
