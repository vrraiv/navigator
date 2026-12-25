using System.Diagnostics;
using System.Runtime.InteropServices;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Global low-level keyboard hook (WH_KEYBOARD_LL) watching for:
/// 1) Ctrl + Shift + Esc
/// 2) Double-tap Esc within 450ms
/// Immediately cancels the active CancellationTokenSource and raises Triggered.
/// Ignores synthetic (LLKHF_INJECTED) keystrokes so agent-injected Escape keys do not self-trigger.
/// </summary>
public sealed class KillSwitchService : IDisposable
{
    private const long DoubleTapWindowMs = 450;

    private readonly NativeMethods.LowLevelKeyboardProc _hookCallback;
    private readonly object _sync = new();
    private IntPtr _hookId = IntPtr.Zero;
    private CancellationTokenSource? _activeCts;
    private long _lastEscapeTickMs;
    private bool _disposed;

    public event Action<string>? Triggered;

    public bool IsHookInstalled => _hookId != IntPtr.Zero;

    public KillSwitchService()
    {
        // Keep a rooted delegate reference so GC never collects the unmanaged hook callback.
        _hookCallback = HookCallback;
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
            if (msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

                // Only respond to physical hardware key presses, not our own SendInput keystrokes.
                bool isInjected = (info.flags & NativeMethods.LLKHF_INJECTED) != 0;
                if (!isInjected && info.vkCode == NativeMethods.VK_ESCAPE)
                {
                    bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                    bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;

                    if (ctrlDown && shiftDown)
                    {
                        _lastEscapeTickMs = 0;
                        FireKillSwitch("Ctrl+Shift+Esc kill-switch");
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

        if (ctsToCancel is not null && !ctsToCancel.IsCancellationRequested)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed after run completion.
            }
        }

        // Dispatch event off the critical keyboard hook callback path.
        var handler = Triggered;
        if (handler is not null)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var (cb, r) = ((Action<string>, string))state!;
                cb(r);
            }, (handler, reason));
        }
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
