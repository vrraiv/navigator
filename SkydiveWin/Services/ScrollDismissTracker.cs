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
    public const double WheelDecayHalfLifeMs = 5000.0;   // Signed running total decays smoothly so spaced nudges still add up while alternating jitter cancels.
    public const long WindowCooldownMs = 350;
    public const double ScrollbarDragMinDeltaDip = 16.0;
    public const double VerticalScrollbarBandWidthDip = 36.0;
    public const double VerticalScrollbarRightMarginDip = 2.0;
    public const double VerticalScrollbarTopInsetDip = 44.0;
    public const double VerticalScrollbarBottomInsetDip = 20.0;
    public const double HorizontalScrollbarBandHeightDip = 30.0;
    public const double HorizontalScrollbarBottomMarginDip = 2.0;
    public const double HorizontalScrollbarLeftInsetDip = 16.0;
    public const int VkPageUp = NativeMethods.VK_PRIOR;
    public const int VkPageDown = NativeMethods.VK_NEXT;
    public const int ObjIdVScroll = NativeMethods.OBJID_VSCROLL;
    public const int ObjIdHScroll = NativeMethods.OBJID_HSCROLL;

    private sealed class WindowScrollState
    {
        public double SignedVerticalWheel;
        public long LastVerticalWheelTickMs = long.MinValue;
        public double SignedHorizontalWheel;
        public long LastHorizontalWheelTickMs = long.MinValue;
        public long LastTriggeredTickMs = long.MinValue;
    }

    private readonly record struct PendingScrollbarDrag(
        IntPtr RootHwnd,
        PhysicalPoint DownPoint,
        PhysicalRect BandRect,
        bool IsVerticalTrack,
        int MinDragDeltaPx);

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, WindowScrollState> _states = new();
    private PendingScrollbarDrag? _pendingDrag;
    private int _hasPendingDrag;

    /// <summary>
    /// Fast lock-free flag allowing the mouse hook to skip WM_MOUSEMOVE / WM_LBUTTONUP in nanoseconds
    /// whenever no scrollbar-band press is currently in progress.
    /// </summary>
    public bool HasPendingDrag => Volatile.Read(ref _hasPendingDrag) != 0;

    /// <summary>
    /// Accumulates signed wheel/touchpad deltas per axis with exponential decay so spaced small nudges
    /// in the same direction add up to a scroll while back-and-forth micro-jitter cancels out.
    /// </summary>
    public bool EvaluateWheel(IntPtr rootHwnd, int wheelDelta, long nowMs, bool isHorizontal = false)
    {
        if (rootHwnd == IntPtr.Zero || wheelDelta == 0)
        {
            return false;
        }

        lock (_sync)
        {
            WindowScrollState state = GetOrCreate(rootHwnd);
            if (IsInCooldown(state, nowMs))
            {
                return false;
            }

            ref double running = ref (isHorizontal ? ref state.SignedHorizontalWheel : ref state.SignedVerticalWheel);
            ref long lastTick = ref (isHorizontal ? ref state.LastHorizontalWheelTickMs : ref state.LastVerticalWheelTickMs);

            if (running != 0.0 && lastTick != long.MinValue)
            {
                long dt = nowMs - lastTick;
                if (dt >= 60_000)
                {
                    running = 0.0;
                }
                else if (dt > 0)
                {
                    running *= Math.Pow(0.5, dt / WheelDecayHalfLifeMs);
                }
            }

            lastTick = nowMs;
            running += wheelDelta;
            if (Math.Abs(running) < WheelTriggerThreshold)
            {
                return false;
            }

            ResetWheelTotals(state);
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
    /// Parses a key string sent through Navigator's press_key tool (such as "PageDown", "pgdn",
    /// "page_up", or "Shift+PageDown") into a scroll virtual key while flagging Alt chords.
    /// </summary>
    public static bool TryParseScrollKey(string? keyChord, out int virtualKey, out bool altDown)
    {
        virtualKey = 0;
        altDown = false;
        if (string.IsNullOrWhiteSpace(keyChord))
        {
            return false;
        }

        string[] parts = keyChord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        foreach (string part in parts)
        {
            string norm = part.Trim().ToLowerInvariant();
            if (norm is "alt" or "menu" or "lalt" or "ralt")
            {
                altDown = true;
            }
            else if (norm is "pageup" or "pgup" or "page_up" or "prior")
            {
                virtualKey = NativeMethods.VK_PRIOR;
            }
            else if (norm is "pagedown" or "pgdn" or "page_down" or "next")
            {
                virtualKey = NativeMethods.VK_NEXT;
            }
        }

        return virtualKey != 0;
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
    /// Records a left-button press if it lands inside a tracked window's DPI-scaled vertical or horizontal
    /// scrollbar band (catching custom/PDFium canvas scrollbars that do not emit native OBJID_VSCROLL events).
    /// </summary>
    public bool RecordPointerDown(IntPtr rootHwnd, PhysicalRect windowRect, PhysicalPoint downPt, double dpiScale = 1.0)
    {
        double scale = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 1.0, 4.0) : 1.0;
        int minWinW = (int)Math.Round(200.0 * scale);
        int minWinH = (int)Math.Round(140.0 * scale);

        lock (_sync)
        {
            SetPendingDragLocked(null);

            if (rootHwnd == IntPtr.Zero || windowRect.Width < minWinW || windowRect.Height < minWinH)
            {
                return false;
            }

            int vBandWidth = (int)Math.Round(VerticalScrollbarBandWidthDip * scale);
            int vRightMargin = (int)Math.Round(VerticalScrollbarRightMarginDip * scale);
            int vTopInset = (int)Math.Round(VerticalScrollbarTopInsetDip * scale);
            int vBottomInset = (int)Math.Round(VerticalScrollbarBottomInsetDip * scale);
            int minDragDelta = Math.Max(8, (int)Math.Round(ScrollbarDragMinDeltaDip * scale));

            var verticalBand = new PhysicalRect(
                windowRect.Right - vBandWidth,
                windowRect.Top + vTopInset,
                Math.Max(0, vBandWidth - vRightMargin),
                Math.Max(0, windowRect.Height - vTopInset - vBottomInset));

            if (!verticalBand.IsEmpty && ContainsPoint(verticalBand, downPt))
            {
                SetPendingDragLocked(new PendingScrollbarDrag(rootHwnd, downPt, verticalBand, IsVerticalTrack: true, minDragDelta));
                return true;
            }

            int hBandHeight = (int)Math.Round(HorizontalScrollbarBandHeightDip * scale);
            int hBottomMargin = (int)Math.Round(HorizontalScrollbarBottomMarginDip * scale);
            int hLeftInset = (int)Math.Round(HorizontalScrollbarLeftInsetDip * scale);

            var horizontalBand = new PhysicalRect(
                windowRect.Left + hLeftInset,
                windowRect.Bottom - hBandHeight,
                Math.Max(0, windowRect.Width - hLeftInset - vBandWidth),
                Math.Max(0, hBandHeight - hBottomMargin));

            if (!horizontalBand.IsEmpty && ContainsPoint(horizontalBand, downPt))
            {
                SetPendingDragLocked(new PendingScrollbarDrag(rootHwnd, downPt, horizontalBand, IsVerticalTrack: false, minDragDelta));
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Evaluates mouse movement while a scrollbar-band press is pending so thumb drags fade marks live
    /// instead of waiting for button release, while immediately cancelling off-axis window-resize drags.
    /// </summary>
    public IntPtr EvaluatePointerMove(PhysicalPoint movePt, long nowMs)
    {
        if (!HasPendingDrag)
        {
            return IntPtr.Zero;
        }

        lock (_sync)
        {
            if (_pendingDrag is not { } d)
            {
                SetPendingDragLocked(null);
                return IntPtr.Zero;
            }

            int dx = Math.Abs(movePt.X - d.DownPoint.X);
            int dy = Math.Abs(movePt.Y - d.DownPoint.Y);
            int axisDelta = d.IsVerticalTrack ? dy : dx;
            int crossDelta = d.IsVerticalTrack ? dx : dy;

            if (axisDelta >= d.MinDragDeltaPx && axisDelta > crossDelta * 2)
            {
                SetPendingDragLocked(null);
                return TryTriggerWindowLocked(d.RootHwnd, nowMs) ? d.RootHwnd : IntPtr.Zero;
            }

            if (crossDelta >= d.MinDragDeltaPx && crossDelta > axisDelta * 2)
            {
                // Off-axis drag (e.g. horizontal window resize from right border or dragging into content): cancel.
                SetPendingDragLocked(null);
            }

            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Completes a tracked scrollbar-band press on button release: catches both fast thumb drags
    /// and zero-drag clicks on custom scrollbar tracks (press and release inside the same band),
    /// while still ignoring off-axis window-resize drags and aborted clicks released outside the band.
    /// </summary>
    public IntPtr EvaluatePointerUp(PhysicalPoint upPt, long nowMs)
    {
        PendingScrollbarDrag? drag;
        lock (_sync)
        {
            drag = _pendingDrag;
            SetPendingDragLocked(null);
        }

        if (drag is not { } d)
        {
            return IntPtr.Zero;
        }

        int dx = Math.Abs(upPt.X - d.DownPoint.X);
        int dy = Math.Abs(upPt.Y - d.DownPoint.Y);
        int axisDelta = d.IsVerticalTrack ? dy : dx;
        int crossDelta = d.IsVerticalTrack ? dx : dy;

        bool isOffAxisDrag = crossDelta >= d.MinDragDeltaPx && crossDelta > axisDelta * 2;
        if (isOffAxisDrag)
        {
            return IntPtr.Zero;
        }

        bool isAxisDrag = axisDelta >= d.MinDragDeltaPx && axisDelta > crossDelta * 2;
        bool isTrackClick = ContainsPoint(d.BandRect, upPt);
        if (!isAxisDrag && !isTrackClick)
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
                SetPendingDragLocked(null);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _states.Clear();
            SetPendingDragLocked(null);
        }
    }

    private void SetPendingDragLocked(PendingScrollbarDrag? drag)
    {
        _pendingDrag = drag;
        Volatile.Write(ref _hasPendingDrag, drag.HasValue ? 1 : 0);
    }

    private bool TryTriggerWindow(IntPtr rootHwnd, long nowMs)
    {
        lock (_sync)
        {
            return TryTriggerWindowLocked(rootHwnd, nowMs);
        }
    }

    private bool TryTriggerWindowLocked(IntPtr rootHwnd, long nowMs)
    {
        WindowScrollState state = GetOrCreate(rootHwnd);
        if (IsInCooldown(state, nowMs))
        {
            return false;
        }

        ResetWheelTotals(state);
        state.LastTriggeredTickMs = nowMs;
        return true;
    }

    private static void ResetWheelTotals(WindowScrollState state)
    {
        state.SignedVerticalWheel = 0.0;
        state.LastVerticalWheelTickMs = long.MinValue;
        state.SignedHorizontalWheel = 0.0;
        state.LastHorizontalWheelTickMs = long.MinValue;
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

    private static bool ContainsPoint(PhysicalRect rect, PhysicalPoint pt) =>
        pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;

    private static bool IsInCooldown(WindowScrollState state, long nowMs) =>
        state.LastTriggeredTickMs != long.MinValue
        && (nowMs - state.LastTriggeredTickMs) >= 0
        && (nowMs - state.LastTriggeredTickMs) < WindowCooldownMs;
}

/// <summary>
/// On-demand low-level mouse hook (WH_MOUSE_LL) running on its own dedicated Win32 message-loop thread
/// ONLY while anchored model-drawn annotations are pinned on screen. Keeps the system cursor completely
/// decoupled from WPF UI-thread stalls, detects wheel/touchpad scrolls and live scrollbar-band clicks/drags
/// without intercepting input, and coordinates with PageUp/PageDown and WinEvent OBJID_VSCROLL/OBJID_HSCROLL.
/// </summary>
public sealed class ScrollDismissTracker : IDisposable
{
    private readonly object _lifecycleLock = new();
    private readonly NativeMethods.LowLevelMouseProc _mouseProc;
    private readonly Func<IntPtr, bool> _isTrackedWindow;
    private readonly Action<IntPtr> _onWindowScrolled;
    private readonly ScrollDismissPolicy _policy = new();
    private Thread? _hookThread;
    private int _hookThreadId;
    private int _hookGeneration;
    private IntPtr _mouseHook = IntPtr.Zero;
    private bool _disposed;

    public ScrollDismissTracker(Func<IntPtr, bool> isTrackedWindow, Action<IntPtr> onWindowScrolled)
    {
        _isTrackedWindow = isTrackedWindow;
        _onWindowScrolled = onWindowScrolled;
        _mouseProc = MouseHookCallback;
    }

    public bool IsHookInstalled => Volatile.Read(ref _mouseHook) != IntPtr.Zero;
    internal uint HookThreadId => unchecked((uint)Volatile.Read(ref _hookThreadId));

    /// <summary>
    /// Starts or stops the dedicated WH_MOUSE_LL hook thread. Safe to call from any thread (including WPF UI thread);
    /// the hook callback never blocks on WPF so joining the hook thread during deactivation cannot deadlock.
    /// </summary>
    public void SetActive(bool active)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            if (active)
            {
                StartHookThreadLocked();
            }
            else
            {
                StopHookThreadLocked();
                _policy.Clear();
            }
        }
    }

    public void ForgetWindow(IntPtr rootHwnd) => _policy.ForgetWindow(rootHwnd);

    public bool NotifyWheelForVerification(IntPtr rootHwnd, int wheelDelta, bool isHorizontal = false)
    {
        if (_disposed || !_isTrackedWindow(rootHwnd))
        {
            return false;
        }

        if (_policy.EvaluateWheel(rootHwnd, wheelDelta, Environment.TickCount64, isHorizontal))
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

    private void StartHookThreadLocked()
    {
        if (_disposed)
        {
            return;
        }

        if (_hookThread is { IsAlive: true } && Volatile.Read(ref _mouseHook) != IntPtr.Zero)
        {
            return;
        }

        // If an earlier hook thread died unexpectedly, clean up before restarting.
        StopHookThreadLocked();

        int generation = Interlocked.Increment(ref _hookGeneration);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunHookMessageLoop(generation, ready))
        {
            IsBackground = true,
            Name = "Navigator.ScrollMouseHook",
            Priority = ThreadPriority.AboveNormal
        };

        _hookThread = thread;
        thread.Start();
        ready.Task.Wait(TimeSpan.FromMilliseconds(1000));
    }

    private void StopHookThreadLocked()
    {
        Interlocked.Increment(ref _hookGeneration);
        Thread? thread = _hookThread;
        uint tid = unchecked((uint)Volatile.Read(ref _hookThreadId));
        _hookThread = null;

        if (tid != 0)
        {
            NativeMethods.PostThreadMessage(tid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(1500);
        }
    }

    private void RunHookMessageLoop(int generation, TaskCompletionSource<bool> ready)
    {
        IntPtr hook = IntPtr.Zero;
        try
        {
            if (_disposed || Volatile.Read(ref _hookGeneration) != generation)
            {
                ready.TrySetResult(false);
                return;
            }

            // Force Win32 message queue creation BEFORE signaling ready so PostThreadMessage(WM_QUIT) always succeeds.
            NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
            uint tid = NativeMethods.GetCurrentThreadId();
            Volatile.Write(ref _hookThreadId, unchecked((int)tid));

            using var proc = Process.GetCurrentProcess();
            using var mod = proc.MainModule;
            IntPtr hMod = NativeMethods.GetModuleHandle(mod?.ModuleName);
            hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);
            Volatile.Write(ref _mouseHook, hook);

            ready.TrySetResult(hook != IntPtr.Zero);
            if (hook == IntPtr.Zero || _disposed || Volatile.Read(ref _hookGeneration) != generation)
            {
                return;
            }

            while (!_disposed
                   && Volatile.Read(ref _hookGeneration) == generation
                   && NativeMethods.GetMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessage(ref msg);
            }
        }
        catch
        {
            ready.TrySetResult(false);
        }
        finally
        {
            if (hook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(hook);
            }

            Volatile.Write(ref _mouseHook, IntPtr.Zero);
            Volatile.Write(ref _hookThreadId, 0);
            ready.TrySetResult(false);
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                // Fast-path: 99.99% of mouse moves skip marshalling completely when no scrollbar drag is pending.
                if (_policy.HasPendingDrag)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    IntPtr scrolledRoot = _policy.EvaluatePointerMove(
                        new PhysicalPoint(info.pt.X, info.pt.Y),
                        Environment.TickCount64);
                    if (scrolledRoot != IntPtr.Zero && _isTrackedWindow(scrolledRoot))
                    {
                        DispatchScrollDetected(scrolledRoot);
                    }
                }
            }
            else if (msg is NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                short delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                if (delta != 0)
                {
                    IntPtr hit = NativeMethods.WindowFromPoint(info.pt);
                    IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetRootWindow(hit) : IntPtr.Zero;
                    bool isHorizontal = msg == NativeMethods.WM_MOUSEHWHEEL;
                    if (root != IntPtr.Zero
                        && _isTrackedWindow(root)
                        && _policy.EvaluateWheel(root, delta, Environment.TickCount64, isHorizontal))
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
                    double dpiScale = NativeMethods.GetWindowDpiScale(root);
                    _policy.RecordPointerDown(
                        root,
                        new PhysicalRect(wr.Left, wr.Top, wr.Width, wr.Height),
                        new PhysicalPoint(info.pt.X, info.pt.Y),
                        dpiScale);
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                if (_policy.HasPendingDrag)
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
        }

        return NativeMethods.CallNextHookEx(Volatile.Read(ref _mouseHook), nCode, wParam, lParam);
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
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopHookThreadLocked();
            _policy.Clear();
        }
    }
}
