using System.Diagnostics;
using System.Runtime.InteropServices;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Pure, screen-free policy deciding when scroll input on an anchored window should fade out
/// that window's pinned model-drawn annotations.
///
/// Phase 5b time-boxed experiment conclusion: neither UIA ScrollPattern (absent/unreliable on
/// Chrome/Edge PDF viewers and nested containers) nor PrintWindow pixel matching (117-273 ms/frame
/// lag on Chromium, fragile on sticky headers/blank margins) can track both scrolling PDFs and
/// browser pages reliably. Per docs/IMPLEMENTATION_PLAN.md, marks fade smoothly on scroll instead.
/// </summary>
public sealed class ScrollDismissPolicy
{
    public const int WheelTriggerThreshold = 90;         // Standard mouse detent is 120; absorbs tiny touchpad jitter.
    public const long WheelAccumulationWindowMs = 600;
    public const long WindowCooldownMs = 350;
    public const int ScrollbarDragMinDeltaPx = 16;
    public const int VerticalScrollbarBandWidthPx = 42;
    public const int VerticalScrollbarRightMarginPx = 4;
    public const int HorizontalScrollbarBandHeightPx = 34;
    public const int HorizontalScrollbarBottomMarginPx = 4;
    public const int VkPageUp = NativeMethods.VK_PRIOR;
    public const int VkPageDown = NativeMethods.VK_NEXT;
    public const int ObjIdVScroll = NativeMethods.OBJID_VSCROLL;
    public const int ObjIdHScroll = NativeMethods.OBJID_HSCROLL;

    private sealed class WindowScrollState
    {
        public int AccumulatedWheelAbs;
        public long LastWheelTickMs;
        public long LastTriggeredTickMs = long.MinValue;
    }

    private readonly record struct PendingScrollbarDrag(
        IntPtr RootHwnd,
        PhysicalPoint DownPoint,
        bool IsVerticalTrack);

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, WindowScrollState> _states = new();
    private PendingScrollbarDrag? _pendingDrag;

    /// <summary>
    /// Accumulates wheel/touchpad deltas for <paramref name="rootHwnd"/> and returns true when
    /// accumulated movement crosses <see cref="WheelTriggerThreshold"/> outside the window cooldown.
    /// </summary>
    public bool EvaluateWheel(IntPtr rootHwnd, int wheelDelta, long nowMs)
    {
        if (rootHwnd == IntPtr.Zero || wheelDelta == 0)
        {
            return false;
        }

        int absDelta = Math.Abs(wheelDelta);
        lock (_sync)
        {
            WindowScrollState state = GetOrCreate(rootHwnd);
            if (IsInCooldown(state, nowMs))
            {
                return false;
            }

            if (nowMs - state.LastWheelTickMs > WheelAccumulationWindowMs)
            {
                state.AccumulatedWheelAbs = 0;
            }

            state.LastWheelTickMs = nowMs;
            state.AccumulatedWheelAbs += absDelta;
            if (state.AccumulatedWheelAbs < WheelTriggerThreshold)
            {
                return false;
            }

            state.AccumulatedWheelAbs = 0;
            state.LastTriggeredTickMs = nowMs;
            return true;
        }
    }

    /// <summary>
    /// Evaluates keyboard page-scroll keys (PageUp / PageDown, without Alt) on the foreground window.
    /// </summary>
    public bool EvaluateScrollKey(IntPtr foregroundRootHwnd, int virtualKey, bool altDown, long nowMs)
    {
        if (foregroundRootHwnd == IntPtr.Zero || altDown)
        {
            return false;
        }

        if (virtualKey is not (NativeMethods.VK_PRIOR or NativeMethods.VK_NEXT))
        {
            return false;
        }

        return TryTriggerWindow(foregroundRootHwnd, nowMs);
    }

    /// <summary>
    /// Evaluates WinEvent EVENT_OBJECT_VALUECHANGE on OBJID_VSCROLL / OBJID_HSCROLL for a tracked window.
    /// </summary>
    public bool EvaluateNativeScrollEvent(IntPtr rootHwnd, int idObject, long nowMs)
    {
        if (rootHwnd == IntPtr.Zero)
        {
            return false;
        }

        if (idObject is not (NativeMethods.OBJID_VSCROLL or NativeMethods.OBJID_HSCROLL))
        {
            return false;
        }

        return TryTriggerWindow(rootHwnd, nowMs);
    }

    /// <summary>
    /// Records a left-button press if it lands inside a tracked window's right vertical or bottom horizontal
    /// scrollbar band (catching custom/PDFium canvas scrollbars that do not emit native OBJID_VSCROLL events).
    /// </summary>
    public bool RecordPointerDown(IntPtr rootHwnd, PhysicalRect windowRect, PhysicalPoint downPt)
    {
        lock (_sync)
        {
            _pendingDrag = null;

            if (rootHwnd == IntPtr.Zero || windowRect.Width < 200 || windowRect.Height < 140)
            {
                return false;
            }

            bool inVerticalBand = downPt.X >= windowRect.Right - VerticalScrollbarBandWidthPx
                && downPt.X <= windowRect.Right - VerticalScrollbarRightMarginPx
                && downPt.Y >= windowRect.Top + 40
                && downPt.Y <= windowRect.Bottom - 20;

            if (inVerticalBand)
            {
                _pendingDrag = new PendingScrollbarDrag(rootHwnd, downPt, IsVerticalTrack: true);
                return true;
            }

            bool inHorizontalBand = downPt.Y >= windowRect.Bottom - HorizontalScrollbarBandHeightPx
                && downPt.Y <= windowRect.Bottom - HorizontalScrollbarBottomMarginPx
                && downPt.X >= windowRect.Left + 16
                && downPt.X <= windowRect.Right - VerticalScrollbarBandWidthPx;

            if (inHorizontalBand)
            {
                _pendingDrag = new PendingScrollbarDrag(rootHwnd, downPt, IsVerticalTrack: false);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Completes a tracked scrollbar-band drag on button release and returns the scrolled window handle
    /// when movement along the scrollbar axis meets <see cref="ScrollbarDragMinDeltaPx"/>.
    /// </summary>
    public IntPtr EvaluatePointerUp(PhysicalPoint upPt, long nowMs)
    {
        PendingScrollbarDrag? drag;
        lock (_sync)
        {
            drag = _pendingDrag;
            _pendingDrag = null;
        }

        if (drag is not { } d)
        {
            return IntPtr.Zero;
        }

        int dx = Math.Abs(upPt.X - d.DownPoint.X);
        int dy = Math.Abs(upPt.Y - d.DownPoint.Y);

        bool scrolled = d.IsVerticalTrack
            ? dy >= ScrollbarDragMinDeltaPx && dy > dx * 2
            : dx >= ScrollbarDragMinDeltaPx && dx > dy * 2;

        if (!scrolled)
        {
            return IntPtr.Zero;
        }

        return TryTriggerWindow(d.RootHwnd, nowMs) ? d.RootHwnd : IntPtr.Zero;
    }

    public void ForgetWindow(IntPtr rootHwnd)
    {
        if (rootHwnd == IntPtr.Zero)
        {
            return;
        }

        lock (_sync)
        {
            _states.Remove(rootHwnd);
            if (_pendingDrag is { } d && d.RootHwnd == rootHwnd)
            {
                _pendingDrag = null;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _states.Clear();
            _pendingDrag = null;
        }
    }

    private bool TryTriggerWindow(IntPtr rootHwnd, long nowMs)
    {
        lock (_sync)
        {
            WindowScrollState state = GetOrCreate(rootHwnd);
            if (IsInCooldown(state, nowMs))
            {
                return false;
            }

            state.AccumulatedWheelAbs = 0;
            state.LastTriggeredTickMs = nowMs;
            return true;
        }
    }

    private WindowScrollState GetOrCreate(IntPtr rootHwnd)
    {
        if (!_states.TryGetValue(rootHwnd, out WindowScrollState? state))
        {
            state = new WindowScrollState();
            _states[rootHwnd] = state;
        }

        return state;
    }

    private static bool IsInCooldown(WindowScrollState state, long nowMs) =>
        state.LastTriggeredTickMs != long.MinValue
        && (nowMs - state.LastTriggeredTickMs) >= 0
        && (nowMs - state.LastTriggeredTickMs) < WindowCooldownMs;
}

/// <summary>
/// On-demand low-level mouse hook (WH_MOUSE_LL) installed ONLY while anchored model-drawn annotations
/// are pinned on screen. Detects mouse-wheel/touchpad scrolls and scrollbar-band drags on tracked windows
/// without intercepting or blocking mouse moves, and coordinates with keyboard PageUp/PageDown and WinEvent
/// OBJID_VSCROLL/OBJID_HSCROLL notifications via <see cref="ScrollDismissPolicy"/>.
/// </summary>
public sealed class ScrollDismissTracker : IDisposable
{
    private readonly NativeMethods.LowLevelMouseProc _mouseProc;
    private readonly Func<IntPtr, bool> _isTrackedWindow;
    private readonly Action<IntPtr> _onWindowScrolled;
    private readonly ScrollDismissPolicy _policy = new();
    private IntPtr _mouseHook = IntPtr.Zero;
    private bool _disposed;

    public ScrollDismissTracker(Func<IntPtr, bool> isTrackedWindow, Action<IntPtr> onWindowScrolled)
    {
        _isTrackedWindow = isTrackedWindow;
        _onWindowScrolled = onWindowScrolled;
        _mouseProc = MouseHookCallback;
    }

    public bool IsHookInstalled => _mouseHook != IntPtr.Zero;

    /// <summary>
    /// Installs or uninstalls the WH_MOUSE_LL hook on the calling UI thread.
    /// Must be called from the thread pumping messages (WPF UI thread).
    /// </summary>
    public void SetActive(bool active)
    {
        if (_disposed)
        {
            return;
        }

        if (active)
        {
            InstallMouseHook();
        }
        else
        {
            UninstallMouseHook();
            _policy.Clear();
        }
    }

    public void ForgetWindow(IntPtr rootHwnd) => _policy.ForgetWindow(rootHwnd);

    public bool NotifyWheelForVerification(IntPtr rootHwnd, int wheelDelta)
    {
        if (_disposed || !_isTrackedWindow(rootHwnd))
        {
            return false;
        }

        if (_policy.EvaluateWheel(rootHwnd, wheelDelta, Environment.TickCount64))
        {
            _onWindowScrolled(rootHwnd);
            return true;
        }

        return false;
    }

    public bool NotifyScrollKey(IntPtr foregroundRootHwnd, int virtualKey, bool altDown)
    {
        if (_disposed || !_isTrackedWindow(foregroundRootHwnd))
        {
            return false;
        }

        if (_policy.EvaluateScrollKey(foregroundRootHwnd, virtualKey, altDown, Environment.TickCount64))
        {
            _onWindowScrolled(foregroundRootHwnd);
            return true;
        }

        return false;
    }

    public bool NotifyNativeScrollEvent(IntPtr rootHwnd, int idObject)
    {
        if (_disposed || !_isTrackedWindow(rootHwnd))
        {
            return false;
        }

        if (_policy.EvaluateNativeScrollEvent(rootHwnd, idObject, Environment.TickCount64))
        {
            _onWindowScrolled(rootHwnd);
            return true;
        }

        return false;
    }

    private void InstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero || _disposed)
        {
            return;
        }

        using var proc = Process.GetCurrentProcess();
        using var mod = proc.MainModule;
        IntPtr hMod = NativeMethods.GetModuleHandle(mod?.ModuleName);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            int msg = wParam.ToInt32();
            // Fast-path: ignore WM_MOUSEMOVE and every non-scroll message in nanoseconds.
            if (msg is NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                short delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                if (delta != 0)
                {
                    IntPtr hit = NativeMethods.WindowFromPoint(info.pt);
                    IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetRootWindow(hit) : IntPtr.Zero;
                    if (root != IntPtr.Zero
                        && _isTrackedWindow(root)
                        && _policy.EvaluateWheel(root, delta, Environment.TickCount64))
                    {
                        DispatchScrollDetected(root);
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                IntPtr hit = NativeMethods.WindowFromPoint(info.pt);
                IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetRootWindow(hit) : IntPtr.Zero;
                if (root != IntPtr.Zero
                    && _isTrackedWindow(root)
                    && NativeMethods.GetWindowRect(root, out var wr))
                {
                    _policy.RecordPointerDown(
                        root,
                        new PhysicalRect(wr.Left, wr.Top, wr.Width, wr.Height),
                        new PhysicalPoint(info.pt.X, info.pt.Y));
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                IntPtr scrolledRoot = _policy.EvaluatePointerUp(
                    new PhysicalPoint(info.pt.X, info.pt.Y),
                    Environment.TickCount64);
                if (scrolledRoot != IntPtr.Zero && _isTrackedWindow(scrolledRoot))
                {
                    DispatchScrollDetected(scrolledRoot);
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void DispatchScrollDetected(IntPtr rootHwnd)
    {
        // Always dispatch off the critical WH_MOUSE_LL callback thread so UI work can never stall mouse input.
        ThreadPool.UnsafeQueueUserWorkItem(state =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _onWindowScrolled((IntPtr)state!);
            }
            catch
            {
                // Never propagate exceptions onto the thread pool from hook notifications.
            }
        }, rootHwnd);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UninstallMouseHook();
        _policy.Clear();
    }
}
