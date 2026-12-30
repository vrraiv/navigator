using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Single normalized contact parsed from a Windows Precision Touchpad HID report (UsagePage 0x0D / Usage 0x05).
/// Coordinates are normalized to [0..1] along the touchpad's logical X and Y ranges.
/// </summary>
public readonly record struct TouchpadContactSample(
    int ContactId,
    double NormalizedX,
    double NormalizedY,
    bool TipDown,
    bool Confident);

public enum PointerUpOutcomeKind
{
    None,
    ScrollConfirmed,
    NeedsScrollbarConfirmation
}

public readonly record struct PointerUpEvaluation(
    PointerUpOutcomeKind Kind,
    IntPtr RootHwnd,
    PhysicalPoint DownPoint,
    bool IsVerticalTrack)
{
    public static readonly PointerUpEvaluation None = new(PointerUpOutcomeKind.None, IntPtr.Zero, default, false);
}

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
    public const int WheelTriggerThreshold = 90;                   // Standard mouse detent is 120; absorbs tiny touchpad jitter.
    public const double WheelDecayHalfLifeMs = 5000.0;             // Signed running total decays smoothly so spaced nudges still add up while alternating jitter cancels.
    public const double TouchpadScrollThresholdNormalized = 0.035; // ~3.5% of touchpad axis (~2.5-3.5 mm) catches real two-finger scroll while ignoring two-finger taps.
    public const long TouchpadPairMaxGapMs = 400;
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
        public double SignedTouchpadX;
        public long LastTouchpadXTickMs = long.MinValue;
        public double SignedTouchpadY;
        public long LastTouchpadYTickMs = long.MinValue;
        public long LastTriggeredTickMs = long.MinValue;
    }

    private sealed class TouchpadDeviceState
    {
        public int ExpectedContactCount;
        public uint FrameScanTime;
        public readonly List<TouchpadContactSample> PendingContacts = new(5);
        public (TouchpadContactSample First, TouchpadContactSample Second, long TickMs)? PrevTwoFingers;
    }

    private readonly record struct PendingScrollbarDrag(
        IntPtr RootHwnd,
        PhysicalPoint DownPoint,
        PhysicalRect BandRect,
        bool IsVerticalTrack,
        int MinDragDeltaPx,
        bool ScrollbarConfirmed);

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, WindowScrollState> _states = new();
    private readonly Dictionary<IntPtr, TouchpadDeviceState> _touchpads = new();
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

            AccumulateDecaying(ref running, ref lastTick, wheelDelta, nowMs);
            if (Math.Abs(running) < WheelTriggerThreshold)
            {
                return false;
            }

            ResetScrollTotals(state);
            state.LastTriggeredTickMs = nowMs;
            return true;
        }
    }

    /// <summary>
    /// Assembles logical contact frames from both parallel and serial/hybrid Windows Precision Touchpad HID
    /// reports (UsagePage 0x0D / Usage 0x05) and triggers when two confident fingers pan/scroll in the same
    /// direction past <see cref="TouchpadScrollThresholdNormalized"/>. Rejects 1-finger cursor movement,
    /// clickpad press-and-drag (<paramref name="buttonDown"/>), 3+ finger desktop gestures, two-finger taps,
    /// back-and-forth micro-jitter, and symmetric pinch-to-zoom.
    /// </summary>
    public bool EvaluateTouchpadPacket(
        IntPtr deviceHandle,
        IntPtr targetRootHwnd,
        int reportedContactCount,
        uint scanTime,
        IReadOnlyList<TouchpadContactSample> packetContacts,
        long nowMs,
        bool buttonDown = false) =>
        EvaluateTouchpadPacket(
            deviceHandle,
            reportedContactCount,
            scanTime,
            packetContacts,
            nowMs,
            resolveTargetWindow: () => targetRootHwnd,
            buttonDown: buttonDown) != IntPtr.Zero;

    /// <summary>
    /// Evaluates a Precision Touchpad HID packet and invokes <paramref name="resolveTargetWindow"/> ONLY when
    /// a two-finger movement frame completes (with the physical clickpad button not pressed), returning the
    /// scrolled tracked root HWND (or <see cref="IntPtr.Zero"/>).
    /// </summary>
    public IntPtr EvaluateTouchpadPacket(
        IntPtr deviceHandle,
        int reportedContactCount,
        uint scanTime,
        IReadOnlyList<TouchpadContactSample> packetContacts,
        long nowMs,
        Func<IntPtr> resolveTargetWindow,
        bool buttonDown = false)
    {
        if (packetContacts is null || packetContacts.Count == 0)
        {
            return IntPtr.Zero;
        }

        double dCentroidX = 0.0;
        double dCentroidY = 0.0;
        bool hasTwoFingerPanDelta = false;

        lock (_sync)
        {
            if (!_touchpads.TryGetValue(deviceHandle, out TouchpadDeviceState? dev))
            {
                dev = new TouchpadDeviceState();
                _touchpads[deviceHandle] = dev;
            }

            // A thumb holding down the physical clickpad button while another finger drags produces two contacts
            // with a moving centroid — ignore frames while the physical button is depressed.
            if (buttonDown)
            {
                dev.PendingContacts.Clear();
                dev.ExpectedContactCount = 0;
                dev.PrevTwoFingers = null;
                return IntPtr.Zero;
            }

            if (reportedContactCount > 0)
            {
                dev.PendingContacts.Clear();
                dev.ExpectedContactCount = reportedContactCount;
                dev.FrameScanTime = scanTime;
            }
            else if (dev.ExpectedContactCount <= 0)
            {
                // Orphan continuation packet with no active frame: if fingers lifted, reset gesture tracking.
                bool anyTip = false;
                foreach (var c in packetContacts)
                {
                    if (c.TipDown)
                    {
                        anyTip = true;
                        break;
                    }
                }

                if (!anyTip)
                {
                    dev.PrevTwoFingers = null;
                }

                return IntPtr.Zero;
            }
            else if (dev.FrameScanTime != 0 && scanTime != 0 && scanTime != dev.FrameScanTime)
            {
                // Stale/out-of-order continuation packet from another scan frame.
                dev.PendingContacts.Clear();
                dev.ExpectedContactCount = 0;
                return IntPtr.Zero;
            }

            int remaining = dev.ExpectedContactCount - dev.PendingContacts.Count;
            int toTake = Math.Min(packetContacts.Count, Math.Max(0, remaining));
            for (int i = 0; i < toTake; i++)
            {
                dev.PendingContacts.Add(packetContacts[i]);
            }

            if (dev.PendingContacts.Count < dev.ExpectedContactCount)
            {
                // Waiting for continuation packet(s) in serial/hybrid HID mode (e.g. ELAN Precision Touchpad).
                return IntPtr.Zero;
            }

            // Logical frame complete — filter to confident, touching contacts.
            TouchpadContactSample active0 = default;
            TouchpadContactSample active1 = default;
            int activeCount = 0;
            for (int i = 0; i < dev.PendingContacts.Count; i++)
            {
                TouchpadContactSample c = dev.PendingContacts[i];
                if (!c.TipDown || !c.Confident)
                {
                    continue;
                }

                if (activeCount == 0)
                {
                    active0 = c;
                }
                else if (activeCount == 1)
                {
                    active1 = c;
                }

                activeCount++;
            }

            dev.PendingContacts.Clear();
            dev.ExpectedContactCount = 0;

            if (activeCount != 2)
            {
                dev.PrevTwoFingers = null;
                return IntPtr.Zero;
            }

            if (dev.PrevTwoFingers is { } prev
                && (nowMs - prev.TickMs) >= 0
                && (nowMs - prev.TickMs) <= TouchpadPairMaxGapMs)
            {
                bool matchedDirect = prev.First.ContactId == active0.ContactId && prev.Second.ContactId == active1.ContactId;
                bool matchedSwapped = !matchedDirect && prev.First.ContactId == active1.ContactId && prev.Second.ContactId == active0.ContactId;

                if (matchedDirect || matchedSwapped)
                {
                    TouchpadContactSample p0 = matchedDirect ? prev.First : prev.Second;
                    TouchpadContactSample p1 = matchedDirect ? prev.Second : prev.First;

                    double prevCx = (p0.NormalizedX + p1.NormalizedX) * 0.5;
                    double prevCy = (p0.NormalizedY + p1.NormalizedY) * 0.5;
                    double curCx = (active0.NormalizedX + active1.NormalizedX) * 0.5;
                    double curCy = (active0.NormalizedY + active1.NormalizedY) * 0.5;

                    dCentroidX = curCx - prevCx;
                    dCentroidY = curCy - prevCy;

                    double prevSpread = double.Hypot(p1.NormalizedX - p0.NormalizedX, p1.NormalizedY - p0.NormalizedY);
                    double curSpread = double.Hypot(active1.NormalizedX - active0.NormalizedX, active1.NormalizedY - active0.NormalizedY);
                    double dSpread = Math.Abs(curSpread - prevSpread);
                    double centroidMove = double.Hypot(dCentroidX, dCentroidY);

                    // Reject pure symmetric pinch-to-zoom where finger spacing changes while centroid barely moves.
                    if (centroidMove > 0.0 && centroidMove >= dSpread * 0.75)
                    {
                        hasTwoFingerPanDelta = true;
                    }
                }
            }

            dev.PrevTwoFingers = (active0, active1, nowMs);
        }

        if (!hasTwoFingerPanDelta)
        {
            return IntPtr.Zero;
        }

        IntPtr targetRootHwnd = resolveTargetWindow();
        if (targetRootHwnd == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        lock (_sync)
        {
            WindowScrollState state = GetOrCreate(targetRootHwnd);
            if (IsInCooldown(state, nowMs))
            {
                return IntPtr.Zero;
            }

            AccumulateDecaying(ref state.SignedTouchpadX, ref state.LastTouchpadXTickMs, dCentroidX, nowMs);
            AccumulateDecaying(ref state.SignedTouchpadY, ref state.LastTouchpadYTickMs, dCentroidY, nowMs);

            if (Math.Abs(state.SignedTouchpadX) < TouchpadScrollThresholdNormalized
                && Math.Abs(state.SignedTouchpadY) < TouchpadScrollThresholdNormalized)
            {
                return IntPtr.Zero;
            }

            ResetScrollTotals(state);
            state.LastTriggeredTickMs = nowMs;
            return targetRootHwnd;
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
    /// Decides whether switching OS foreground to <paramref name="newForegroundRootHwnd"/> should fade
    /// model-drawn marks anchored to <paramref name="anchoredRootHwnd"/>. Keeps marks alive when the
    /// user focuses Navigator itself (e.g., to ask a follow-up), opens a menu/popup owned by the
    /// anchored window, or briefly touches the Windows taskbar / Alt+Tab switcher.
    /// </summary>
    public static bool ShouldFadeAnchoredWindowOnForegroundChange(
        IntPtr anchoredRootHwnd,
        IntPtr newForegroundRootHwnd,
        IntPtr newForegroundRootOwnerHwnd,
        bool isNewForegroundSelfProcess,
        string? newForegroundWindowClass)
    {
        if (anchoredRootHwnd == IntPtr.Zero || newForegroundRootHwnd == IntPtr.Zero || isNewForegroundSelfProcess)
        {
            return false;
        }

        if (newForegroundRootHwnd == anchoredRootHwnd || newForegroundRootOwnerHwnd == anchoredRootHwnd)
        {
            return false;
        }

        if (IsTransientShellOrMenuWindowClass(newForegroundWindowClass))
        {
            return false;
        }

        return true;
    }

    private static bool IsTransientShellOrMenuWindowClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
        {
            return false;
        }

        return className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
            || className.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase)
            || className.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase)
            || className.Equals("TaskSwitcherWnd", StringComparison.OrdinalIgnoreCase)
            || className.Equals("MultitaskingViewFrame", StringComparison.OrdinalIgnoreCase)
            || className.Equals("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase)
            || className.Equals("#32768", StringComparison.Ordinal);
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
    /// Records a physical left-button press if it lands inside a tracked window's DPI-scaled vertical or
    /// horizontal scrollbar band. Bare clicks only fade when a real scrollbar is confirmed under the pointer
    /// (<paramref name="scrollbarConfirmed"/> or off-hook confirmation); unconfirmed edge bands fall back to
    /// drag-only detection so toolbar/menu/status-bar clicks never dismiss marks.
    /// </summary>
    public bool RecordPointerDown(
        IntPtr rootHwnd,
        PhysicalRect windowRect,
        PhysicalPoint downPt,
        double dpiScale = 1.0,
        bool scrollbarConfirmed = false)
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
                SetPendingDragLocked(new PendingScrollbarDrag(
                    rootHwnd, downPt, verticalBand, IsVerticalTrack: true, minDragDelta, scrollbarConfirmed));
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
                SetPendingDragLocked(new PendingScrollbarDrag(
                    rootHwnd, downPt, horizontalBand, IsVerticalTrack: false, minDragDelta, scrollbarConfirmed));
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
    /// Completes a tracked scrollbar-band press on button release. Returns:
    /// - <see cref="PointerUpOutcomeKind.ScrollConfirmed"/> for along-axis thumb drags or confirmed scrollbar track clicks;
    /// - <see cref="PointerUpOutcomeKind.NeedsScrollbarConfirmation"/> for unconfirmed bare clicks inside the band so the
    ///   caller can verify a real scrollbar exists off the hook thread (falling back to drag-only if not confirmed);
    /// - <see cref="PointerUpOutcomeKind.None"/> for off-axis resize drags, aborted drags released outside the band, or idle clicks.
    /// </summary>
    public PointerUpEvaluation EvaluatePointerUpDetailed(PhysicalPoint upPt, long nowMs)
    {
        PendingScrollbarDrag? drag;
        lock (_sync)
        {
            drag = _pendingDrag;
            SetPendingDragLocked(null);
        }

        if (drag is not { } d)
        {
            return PointerUpEvaluation.None;
        }

        int dx = Math.Abs(upPt.X - d.DownPoint.X);
        int dy = Math.Abs(upPt.Y - d.DownPoint.Y);
        int axisDelta = d.IsVerticalTrack ? dy : dx;
        int crossDelta = d.IsVerticalTrack ? dx : dy;

        bool isOffAxisDrag = crossDelta >= d.MinDragDeltaPx && crossDelta > axisDelta * 2;
        if (isOffAxisDrag)
        {
            return PointerUpEvaluation.None;
        }

        bool isAxisDrag = axisDelta >= d.MinDragDeltaPx && axisDelta > crossDelta * 2;
        if (isAxisDrag)
        {
            return TryTriggerWindow(d.RootHwnd, nowMs)
                ? new PointerUpEvaluation(PointerUpOutcomeKind.ScrollConfirmed, d.RootHwnd, d.DownPoint, d.IsVerticalTrack)
                : PointerUpEvaluation.None;
        }

        bool isBareClickInBand = ContainsPoint(d.BandRect, upPt);
        if (!isBareClickInBand)
        {
            return PointerUpEvaluation.None;
        }

        if (d.ScrollbarConfirmed)
        {
            return TryTriggerWindow(d.RootHwnd, nowMs)
                ? new PointerUpEvaluation(PointerUpOutcomeKind.ScrollConfirmed, d.RootHwnd, d.DownPoint, d.IsVerticalTrack)
                : PointerUpEvaluation.None;
        }

        return new PointerUpEvaluation(PointerUpOutcomeKind.NeedsScrollbarConfirmation, d.RootHwnd, d.DownPoint, d.IsVerticalTrack);
    }

    /// <summary>
    /// Convenience wrapper returning the scrolled HWND only when scroll is already confirmed
    /// (along-axis drag or a bare click with <c>scrollbarConfirmed: true</c>).
    /// </summary>
    public IntPtr EvaluatePointerUp(PhysicalPoint upPt, long nowMs)
    {
        PointerUpEvaluation eval = EvaluatePointerUpDetailed(upPt, nowMs);
        return eval.Kind == PointerUpOutcomeKind.ScrollConfirmed ? eval.RootHwnd : IntPtr.Zero;
    }

    /// <summary>
    /// Called off the hook thread once a bare click in the edge band is confirmed to have hit a real scrollbar.
    /// </summary>
    public bool ConfirmScrollbarTrackClick(IntPtr rootHwnd, long nowMs)
    {
        if (rootHwnd == IntPtr.Zero)
        {
            return false;
        }

        return TryTriggerWindow(rootHwnd, nowMs);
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
            _touchpads.Clear();
            SetPendingDragLocked(null);
        }
    }

    private static void AccumulateDecaying(ref double running, ref long lastTick, double delta, long nowMs)
    {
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
        running += delta;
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

        ResetScrollTotals(state);
        state.LastTriggeredTickMs = nowMs;
        return true;
    }

    private static void ResetScrollTotals(WindowScrollState state)
    {
        state.SignedVerticalWheel = 0.0;
        state.LastVerticalWheelTickMs = long.MinValue;
        state.SignedHorizontalWheel = 0.0;
        state.LastHorizontalWheelTickMs = long.MinValue;
        state.SignedTouchpadX = 0.0;
        state.LastTouchpadXTickMs = long.MinValue;
        state.SignedTouchpadY = 0.0;
        state.LastTouchpadYTickMs = long.MinValue;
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
/// On-demand scroll detector running on its own dedicated Win32 message-loop thread ONLY while anchored
/// model-drawn annotations are pinned on screen. Combines:
/// 1) WH_MOUSE_LL for mouse wheel / legacy touchpad wheel and live DPI-scaled scrollbar-band drags
///    (plus off-hook scrollbar confirmation for bare track clicks; injected clicks ignored).
/// 2) Message-only Raw Input (RIDEV_INPUTSINK on HID Digitizer Touch Pad 0x0D/0x05) so two-finger
///    Windows Precision Touchpad scrolling is caught even on DirectManipulation apps (Edge, Chrome, PDFs)
///    where Windows never synthesizes WM_MOUSEWHEEL.
/// 3) PageUp/PageDown (via KillSwitchService + AgentController) and WinEvent OBJID_VSCROLL/OBJID_HSCROLL.
///
/// All native buffers and HID device capability caches are strictly per-thread inside <see cref="HookThreadSession"/>,
/// a new thread is never spawned while an older thread is still alive, and process-wide Raw Input teardown is guarded
/// by generation ownership so a retiring thread can never disturb a newer generation.
/// </summary>
public sealed class ScrollDismissTracker : IDisposable
{
    private readonly record struct FingerLinkCap(
        ushort LinkCollection,
        int XMin,
        int XMax,
        int YMin,
        int YMax,
        bool HasTipSwitch,
        bool HasConfidence);

    private sealed class TouchpadDeviceCaps : IDisposable
    {
        public IntPtr PreparsedData { get; }
        public byte ReportId { get; }
        public ushort InputReportByteLength { get; }
        public bool HasContactCount { get; }
        public bool HasScanTime { get; }
        public bool HasClickButton { get; }
        public IReadOnlyList<FingerLinkCap> Fingers { get; }

        public TouchpadDeviceCaps(
            IntPtr preparsedData,
            byte reportId,
            ushort inputReportByteLength,
            bool hasContactCount,
            bool hasScanTime,
            bool hasClickButton,
            IReadOnlyList<FingerLinkCap> fingers)
        {
            PreparsedData = preparsedData;
            ReportId = reportId;
            InputReportByteLength = inputReportByteLength;
            HasContactCount = hasContactCount;
            HasScanTime = hasScanTime;
            HasClickButton = hasClickButton;
            Fingers = fingers;
        }

        public void Dispose()
        {
            if (PreparsedData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(PreparsedData);
            }
        }
    }

    /// <summary>
    /// Strictly thread-local native state (preparsed HID caches, raw-input read buffer, rooted hook/WndProc
    /// delegates) owned solely by one hook thread instance so exiting threads can never free buffers in use by another.
    /// </summary>
    private sealed class HookThreadSession : IDisposable
    {
        private readonly ScrollDismissTracker _owner;
        private readonly Dictionary<IntPtr, TouchpadDeviceCaps?> _touchpadCapsCache = new();
        private readonly List<TouchpadContactSample> _reusableContacts = new(5);
        private readonly ushort[] _reusableUsageBuf = new ushort[16];
        private IntPtr _rawInputBuffer = IntPtr.Zero;
        private uint _rawInputBufferSize;

        public int Generation { get; }
        public IntPtr LocalMouseHook { get; set; }
        public NativeMethods.LowLevelMouseProc MouseProc { get; }
        public NativeMethods.WndProcDelegate RawInputWndProc { get; }

        public HookThreadSession(ScrollDismissTracker owner, int generation)
        {
            _owner = owner;
            Generation = generation;
            MouseProc = OnMouseHook;
            RawInputWndProc = OnRawInputWndProc;
        }

        private IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam) =>
            _owner.HandleMouseHook(this, nCode, wParam, lParam);

        private IntPtr OnRawInputWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == NativeMethods.WM_INPUT
                && !_owner._disposed
                && Volatile.Read(ref _owner._hookGeneration) == Generation)
            {
                try
                {
                    ProcessRawInputMessage(lParam);
                }
                catch
                {
                    // Never throw across native WndProc boundaries.
                }
            }

            return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void ProcessRawInputMessage(IntPtr hRawInput)
        {
            uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
            uint size = 0;
            if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0
                || size < headerSize + 8
                || size > 65536)
            {
                return;
            }

            if (_rawInputBuffer == IntPtr.Zero || _rawInputBufferSize < size)
            {
                if (_rawInputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_rawInputBuffer);
                }

                _rawInputBuffer = Marshal.AllocHGlobal((int)size);
                _rawInputBufferSize = size;
            }

            uint bytesRead = NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, _rawInputBuffer, ref size, headerSize);
            if (bytesRead == unchecked((uint)-1) || bytesRead < headerSize + 8)
            {
                return;
            }

            var header = Marshal.PtrToStructure<NativeMethods.RAWINPUTHEADER>(_rawInputBuffer);
            if (header.dwType != NativeMethods.RIM_TYPEHID || header.hDevice == IntPtr.Zero)
            {
                return;
            }

            TouchpadDeviceCaps? caps = GetOrLoadTouchpadCaps(header.hDevice);
            if (caps is null || caps.Fingers.Count == 0)
            {
                return;
            }

            int dwSizeHid = Marshal.ReadInt32(_rawInputBuffer, (int)headerSize);
            int dwCount = Marshal.ReadInt32(_rawInputBuffer, (int)headerSize + 4);
            if (dwSizeHid <= 0 || dwCount <= 0 || (long)headerSize + 8 + (long)dwSizeHid * dwCount > bytesRead)
            {
                return;
            }

            long nowMs = Environment.TickCount64;
            for (int r = 0; r < dwCount; r++)
            {
                IntPtr reportPtr = IntPtr.Add(_rawInputBuffer, (int)headerSize + 8 + r * dwSizeHid);
                if (caps.ReportId != 0 && Marshal.ReadByte(reportPtr) != caps.ReportId)
                {
                    continue;
                }

                bool clickButtonDown = false;
                if (caps.HasClickButton)
                {
                    uint btnLen = (uint)_reusableUsageBuf.Length;
                    if (NativeMethods.HidP_GetUsages(
                            NativeMethods.HIDP_INPUT,
                            NativeMethods.HID_USAGE_PAGE_BUTTON,
                            0,
                            _reusableUsageBuf,
                            ref btnLen,
                            caps.PreparsedData,
                            reportPtr,
                            (uint)dwSizeHid) == NativeMethods.HIDP_STATUS_SUCCESS)
                    {
                        for (int b = 0; b < btnLen; b++)
                        {
                            if (_reusableUsageBuf[b] == NativeMethods.HID_USAGE_BUTTON_PRIMARY)
                            {
                                clickButtonDown = true;
                                break;
                            }
                        }
                    }
                }

                int contactCount = 0;
                if (caps.HasContactCount
                    && NativeMethods.HidP_GetUsageValue(
                        NativeMethods.HIDP_INPUT,
                        NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                        0,
                        NativeMethods.HID_USAGE_DIGITIZER_CONTACT_COUNT,
                        out uint cc,
                        caps.PreparsedData,
                        reportPtr,
                        (uint)dwSizeHid) == NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    contactCount = (int)cc;
                }

                uint scanTime = 0;
                if (caps.HasScanTime)
                {
                    NativeMethods.HidP_GetUsageValue(
                        NativeMethods.HIDP_INPUT,
                        NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                        0,
                        NativeMethods.HID_USAGE_DIGITIZER_SCAN_TIME,
                        out scanTime,
                        caps.PreparsedData,
                        reportPtr,
                        (uint)dwSizeHid);
                }

                _reusableContacts.Clear();
                for (int f = 0; f < caps.Fingers.Count; f++)
                {
                    FingerLinkCap fc = caps.Fingers[f];
                    if (NativeMethods.HidP_GetUsageValue(
                            NativeMethods.HIDP_INPUT,
                            NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                            fc.LinkCollection,
                            NativeMethods.HID_USAGE_DIGITIZER_CONTACT_ID,
                            out uint contactId,
                            caps.PreparsedData,
                            reportPtr,
                            (uint)dwSizeHid) != NativeMethods.HIDP_STATUS_SUCCESS)
                    {
                        continue;
                    }

                    if (NativeMethods.HidP_GetUsageValue(
                            NativeMethods.HIDP_INPUT,
                            NativeMethods.HID_USAGE_PAGE_GENERIC,
                            fc.LinkCollection,
                            NativeMethods.HID_USAGE_GENERIC_X,
                            out uint rawX,
                            caps.PreparsedData,
                            reportPtr,
                            (uint)dwSizeHid) != NativeMethods.HIDP_STATUS_SUCCESS)
                    {
                        continue;
                    }

                    if (NativeMethods.HidP_GetUsageValue(
                            NativeMethods.HIDP_INPUT,
                            NativeMethods.HID_USAGE_PAGE_GENERIC,
                            fc.LinkCollection,
                            NativeMethods.HID_USAGE_GENERIC_Y,
                            out uint rawY,
                            caps.PreparsedData,
                            reportPtr,
                            (uint)dwSizeHid) != NativeMethods.HIDP_STATUS_SUCCESS)
                    {
                        continue;
                    }

                    bool tipDown = !fc.HasTipSwitch;
                    bool confident = !fc.HasConfidence;
                    if (fc.HasTipSwitch || fc.HasConfidence)
                    {
                        uint usageLen = (uint)_reusableUsageBuf.Length;
                        if (NativeMethods.HidP_GetUsages(
                                NativeMethods.HIDP_INPUT,
                                NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                                fc.LinkCollection,
                                _reusableUsageBuf,
                                ref usageLen,
                                caps.PreparsedData,
                                reportPtr,
                                (uint)dwSizeHid) == NativeMethods.HIDP_STATUS_SUCCESS)
                        {
                            for (int u = 0; u < usageLen; u++)
                            {
                                if (_reusableUsageBuf[u] == NativeMethods.HID_USAGE_DIGITIZER_TIP_SWITCH)
                                {
                                    tipDown = true;
                                }
                                else if (_reusableUsageBuf[u] == NativeMethods.HID_USAGE_DIGITIZER_CONFIDENCE)
                                {
                                    confident = true;
                                }
                            }
                        }
                    }

                    double normX = Math.Clamp(((double)rawX - fc.XMin) / (fc.XMax - fc.XMin), 0.0, 1.0);
                    double normY = Math.Clamp(((double)rawY - fc.YMin) / (fc.YMax - fc.YMin), 0.0, 1.0);
                    _reusableContacts.Add(new TouchpadContactSample((int)contactId, normX, normY, tipDown, confident));
                }

                if (_reusableContacts.Count == 0)
                {
                    continue;
                }

                int effectiveContactCount = caps.HasContactCount ? contactCount : _reusableContacts.Count;
                IntPtr scrolledRoot = _owner._policy.EvaluateTouchpadPacket(
                    header.hDevice,
                    effectiveContactCount,
                    scanTime,
                    _reusableContacts,
                    nowMs,
                    _owner.ResolveTrackedScrollTargetWindow,
                    buttonDown: clickButtonDown);

                if (scrolledRoot != IntPtr.Zero)
                {
                    _owner.DispatchScrollDetected(scrolledRoot);
                }
            }
        }

        private TouchpadDeviceCaps? GetOrLoadTouchpadCaps(IntPtr hDevice)
        {
            if (_touchpadCapsCache.TryGetValue(hDevice, out TouchpadDeviceCaps? cached))
            {
                return cached;
            }

            TouchpadDeviceCaps? loaded = LoadTouchpadCaps(hDevice);
            _touchpadCapsCache[hDevice] = loaded;
            return loaded;
        }

        public void Dispose()
        {
            foreach (TouchpadDeviceCaps? caps in _touchpadCapsCache.Values)
            {
                caps?.Dispose();
            }
            _touchpadCapsCache.Clear();

            if (_rawInputBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_rawInputBuffer);
                _rawInputBuffer = IntPtr.Zero;
                _rawInputBufferSize = 0;
            }
        }
    }

    private readonly object _lifecycleLock = new();
    private readonly Func<IntPtr, bool> _isTrackedWindow;
    private readonly Action<IntPtr> _onWindowScrolled;
    private readonly ScrollDismissPolicy _policy = new();
    private Thread? _hookThread;
    private int _hookThreadId;
    private int _hookGeneration;
    private int _ownerGeneration;
    private IntPtr _mouseHook = IntPtr.Zero;
    private int _rawInputRegistered;
    private bool _stopping;
    private bool _disposed;

    public ScrollDismissTracker(Func<IntPtr, bool> isTrackedWindow, Action<IntPtr> onWindowScrolled)
    {
        _isTrackedWindow = isTrackedWindow;
        _onWindowScrolled = onWindowScrolled;
    }

    public bool IsHookInstalled => Volatile.Read(ref _mouseHook) != IntPtr.Zero;
    internal uint HookThreadId => unchecked((uint)Volatile.Read(ref _hookThreadId));
    internal bool IsTouchpadRawInputRegistered => Volatile.Read(ref _rawInputRegistered) != 0;

    /// <summary>
    /// Starts or stops the dedicated WH_MOUSE_LL + Precision Touchpad Raw Input thread.
    /// Safe to call from any thread (including WPF UI thread); callbacks never block on WPF.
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

        if (_hookThread is { IsAlive: true } existing)
        {
            if (!_stopping && Volatile.Read(ref _mouseHook) != IntPtr.Zero)
            {
                return;
            }

            // Previous thread is still winding down; give it another chance to exit cleanly and NEVER spawn a second concurrent thread.
            uint existingTid = unchecked((uint)Volatile.Read(ref _hookThreadId));
            if (existingTid != 0)
            {
                NativeMethods.PostThreadMessage(existingTid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            if (existing != Thread.CurrentThread)
            {
                existing.Join(1500);
            }

            if (existing.IsAlive)
            {
                return;
            }

            _hookThread = null;
        }

        _stopping = false;
        int generation = Interlocked.Increment(ref _hookGeneration);
        var session = new HookThreadSession(this, generation);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunHookMessageLoop(session, ready))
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
        _stopping = true;
        Interlocked.Increment(ref _hookGeneration);
        Thread? thread = _hookThread;
        uint tid = unchecked((uint)Volatile.Read(ref _hookThreadId));

        if (tid != 0)
        {
            NativeMethods.PostThreadMessage(tid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(1500);
        }

        // Only forget _hookThread once it has actually exited so StartHookThreadLocked never launches a second concurrent thread.
        if (thread is null || !thread.IsAlive)
        {
            _hookThread = null;
        }
    }

    private void RunHookMessageLoop(HookThreadSession session, TaskCompletionSource<bool> ready)
    {
        IntPtr localHook = IntPtr.Zero;
        IntPtr hMod = IntPtr.Zero;
        IntPtr rawInputHwnd = IntPtr.Zero;
        string? className = null;
        bool registeredRawInput = false;

        try
        {
            if (_disposed || Volatile.Read(ref _hookGeneration) != session.Generation)
            {
                ready.TrySetResult(false);
                return;
            }

            // Force Win32 message queue creation BEFORE signaling ready so PostThreadMessage(WM_QUIT) always succeeds.
            NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
            uint tid = NativeMethods.GetCurrentThreadId();

            using var proc = Process.GetCurrentProcess();
            using var mod = proc.MainModule;
            hMod = NativeMethods.GetModuleHandle(mod?.ModuleName);
            localHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, session.MouseProc, hMod, 0);
            session.LocalMouseHook = localHook;

            if (localHook == IntPtr.Zero || _disposed || Volatile.Read(ref _hookGeneration) != session.Generation)
            {
                ready.TrySetResult(false);
                return;
            }

            // Claim shared generation ownership BEFORE installing process-wide Raw Input so only the owning generation tears it down.
            Interlocked.Exchange(ref _ownerGeneration, session.Generation);
            Volatile.Write(ref _hookThreadId, unchecked((int)tid));
            Volatile.Write(ref _mouseHook, localHook);

            // Create a message-only window on this same hook thread to receive Precision Touchpad Raw Input
            // (DirectManipulation apps like Edge/Chrome consume two-finger touchpad scrolls without sending WM_MOUSEWHEEL).
            (rawInputHwnd, className, registeredRawInput) = TryInstallTouchpadRawInput(hMod, session.RawInputWndProc);
            if (Volatile.Read(ref _ownerGeneration) == session.Generation)
            {
                Volatile.Write(ref _rawInputRegistered, registeredRawInput ? 1 : 0);
            }

            ready.TrySetResult(true);
            if (_disposed || Volatile.Read(ref _hookGeneration) != session.Generation)
            {
                return;
            }

            while (!_disposed
                   && Volatile.Read(ref _hookGeneration) == session.Generation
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
            // Only the generation that still owns shared state unregisters process-wide Raw Input and clears shared fields.
            bool ownsSharedState = Interlocked.CompareExchange(ref _ownerGeneration, 0, session.Generation) == session.Generation;
            if (ownsSharedState)
            {
                if (registeredRawInput)
                {
                    var remove = new[]
                    {
                        new NativeMethods.RAWINPUTDEVICE
                        {
                            usUsagePage = NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                            usUsage = NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD,
                            dwFlags = NativeMethods.RIDEV_REMOVE,
                            hwndTarget = IntPtr.Zero
                        }
                    };
                    NativeMethods.RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
                }

                Volatile.Write(ref _rawInputRegistered, 0);
                Volatile.Write(ref _mouseHook, IntPtr.Zero);
                Volatile.Write(ref _hookThreadId, 0);
            }

            // Strictly thread-local native cleanup: never touches another thread's buffers or handles.
            if (rawInputHwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(rawInputHwnd);
            }

            if (className is not null)
            {
                NativeMethods.UnregisterClass(className, hMod);
            }

            session.Dispose();

            if (localHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(localHook);
            }

            ready.TrySetResult(false);
        }
    }

    private static (IntPtr Hwnd, string? ClassName, bool Registered) TryInstallTouchpadRawInput(
        IntPtr hMod,
        NativeMethods.WndProcDelegate wndProc)
    {
        try
        {
            string className = $"NavigatorPtpScroll_{Guid.NewGuid():N}";
            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
                hInstance = hMod,
                lpszClassName = className
            };

            if (NativeMethods.RegisterClassEx(ref wc) == 0)
            {
                return (IntPtr.Zero, null, false);
            }

            IntPtr hwnd = NativeMethods.CreateWindowEx(
                0,
                className,
                string.Empty,
                0,
                0,
                0,
                0,
                0,
                NativeMethods.HWND_MESSAGE,
                IntPtr.Zero,
                hMod,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                NativeMethods.UnregisterClass(className, hMod);
                return (IntPtr.Zero, null, false);
            }

            var rid = new[]
            {
                new NativeMethods.RAWINPUTDEVICE
                {
                    usUsagePage = NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                    usUsage = NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD,
                    dwFlags = NativeMethods.RIDEV_INPUTSINK,
                    hwndTarget = hwnd
                }
            };

            bool ok = NativeMethods.RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
            if (!ok)
            {
                NativeMethods.DestroyWindow(hwnd);
                NativeMethods.UnregisterClass(className, hMod);
                return (IntPtr.Zero, null, false);
            }

            return (hwnd, className, true);
        }
        catch
        {
            return (IntPtr.Zero, null, false);
        }
    }

    private IntPtr ResolveTrackedScrollTargetWindow()
    {
        if (!NativeMethods.IsScrollInactiveWindowsEnabled())
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            IntPtr fgRoot = fg != IntPtr.Zero ? NativeMethods.GetRootWindow(fg) : IntPtr.Zero;
            return fgRoot != IntPtr.Zero && _isTrackedWindow(fgRoot) ? fgRoot : IntPtr.Zero;
        }

        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
        {
            return IntPtr.Zero;
        }

        IntPtr hit = NativeMethods.WindowFromPoint(pt);
        IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetRootWindow(hit) : IntPtr.Zero;
        return root != IntPtr.Zero && _isTrackedWindow(root) ? root : IntPtr.Zero;
    }

    private IntPtr ResolveWheelTargetRootWindow(NativeMethods.POINT pt)
    {
        if (!NativeMethods.IsScrollInactiveWindowsEnabled())
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            return fg != IntPtr.Zero ? NativeMethods.GetRootWindow(fg) : IntPtr.Zero;
        }

        IntPtr hit = NativeMethods.WindowFromPoint(pt);
        return hit != IntPtr.Zero ? NativeMethods.GetRootWindow(hit) : IntPtr.Zero;
    }

    private static TouchpadDeviceCaps? LoadTouchpadCaps(IntPtr hDevice)
    {
        uint ppSize = 0;
        if (NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, IntPtr.Zero, ref ppSize) != 0
            || ppSize == 0
            || ppSize > 262144)
        {
            return null;
        }

        IntPtr pp = Marshal.AllocHGlobal((int)ppSize);
        bool ownershipTransferred = false;
        try
        {
            if (NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, pp, ref ppSize) == unchecked((uint)-1))
            {
                return null;
            }

            if (NativeMethods.HidP_GetCaps(pp, out NativeMethods.HIDP_CAPS hidCaps) != NativeMethods.HIDP_STATUS_SUCCESS
                || hidCaps.UsagePage != NativeMethods.HID_USAGE_PAGE_DIGITIZER
                || hidCaps.Usage != NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD
                || hidCaps.NumberInputValueCaps == 0)
            {
                return null;
            }

            ushort vcLen = hidCaps.NumberInputValueCaps;
            var valueCaps = new NativeMethods.HIDP_VALUE_CAPS[vcLen];
            if (NativeMethods.HidP_GetValueCaps(NativeMethods.HIDP_INPUT, valueCaps, ref vcLen, pp) != NativeMethods.HIDP_STATUS_SUCCESS)
            {
                return null;
            }

            var buttonCaps = Array.Empty<NativeMethods.HIDP_BUTTON_CAPS>();
            if (hidCaps.NumberInputButtonCaps > 0)
            {
                ushort bcLen = hidCaps.NumberInputButtonCaps;
                buttonCaps = new NativeMethods.HIDP_BUTTON_CAPS[bcLen];
                if (NativeMethods.HidP_GetButtonCaps(NativeMethods.HIDP_INPUT, buttonCaps, ref bcLen, pp) != NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    buttonCaps = Array.Empty<NativeMethods.HIDP_BUTTON_CAPS>();
                }
            }

            bool hasContactCount = false;
            bool hasScanTime = false;
            bool hasClickButton = false;
            byte reportId = 0;

            var fingerBuilders = new SortedDictionary<ushort, (bool HasId, int XMin, int XMax, bool HasX, int YMin, int YMax, bool HasY, bool HasTip, bool HasConf)>();

            for (int i = 0; i < vcLen; i++)
            {
                var vc = valueCaps[i];
                if (vc.IsRange)
                {
                    continue;
                }

                if (vc.LinkCollection == 0 && vc.UsagePage == NativeMethods.HID_USAGE_PAGE_DIGITIZER)
                {
                    if (vc.UsageMin == NativeMethods.HID_USAGE_DIGITIZER_CONTACT_COUNT)
                    {
                        hasContactCount = true;
                        if (reportId == 0 && vc.ReportID != 0)
                        {
                            reportId = vc.ReportID;
                        }
                    }
                    else if (vc.UsageMin == NativeMethods.HID_USAGE_DIGITIZER_SCAN_TIME)
                    {
                        hasScanTime = true;
                    }
                }
                else if (vc.LinkUsagePage == NativeMethods.HID_USAGE_PAGE_DIGITIZER
                         && vc.LinkUsage == NativeMethods.HID_USAGE_DIGITIZER_FINGER)
                {
                    if (reportId == 0 && vc.ReportID != 0)
                    {
                        reportId = vc.ReportID;
                    }

                    fingerBuilders.TryGetValue(vc.LinkCollection, out var cur);
                    if (vc.UsagePage == NativeMethods.HID_USAGE_PAGE_DIGITIZER && vc.UsageMin == NativeMethods.HID_USAGE_DIGITIZER_CONTACT_ID)
                    {
                        cur.HasId = true;
                    }
                    else if (vc.UsagePage == NativeMethods.HID_USAGE_PAGE_GENERIC && vc.UsageMin == NativeMethods.HID_USAGE_GENERIC_X && vc.LogicalMax > vc.LogicalMin)
                    {
                        cur.XMin = vc.LogicalMin;
                        cur.XMax = vc.LogicalMax;
                        cur.HasX = true;
                    }
                    else if (vc.UsagePage == NativeMethods.HID_USAGE_PAGE_GENERIC && vc.UsageMin == NativeMethods.HID_USAGE_GENERIC_Y && vc.LogicalMax > vc.LogicalMin)
                    {
                        cur.YMin = vc.LogicalMin;
                        cur.YMax = vc.LogicalMax;
                        cur.HasY = true;
                    }

                    fingerBuilders[vc.LinkCollection] = cur;
                }
            }

            foreach (var bc in buttonCaps)
            {
                if (bc.IsRange)
                {
                    continue;
                }

                if (bc.LinkCollection == 0
                    && bc.UsagePage == NativeMethods.HID_USAGE_PAGE_BUTTON
                    && bc.UsageMin == NativeMethods.HID_USAGE_BUTTON_PRIMARY)
                {
                    hasClickButton = true;
                    continue;
                }

                if (bc.UsagePage != NativeMethods.HID_USAGE_PAGE_DIGITIZER)
                {
                    continue;
                }

                if (fingerBuilders.TryGetValue(bc.LinkCollection, out var cur))
                {
                    if (bc.UsageMin == NativeMethods.HID_USAGE_DIGITIZER_TIP_SWITCH)
                    {
                        cur.HasTip = true;
                    }
                    else if (bc.UsageMin == NativeMethods.HID_USAGE_DIGITIZER_CONFIDENCE)
                    {
                        cur.HasConf = true;
                    }

                    fingerBuilders[bc.LinkCollection] = cur;
                }
            }

            var fingers = new List<FingerLinkCap>(fingerBuilders.Count);
            foreach (var (lc, b) in fingerBuilders)
            {
                if (b.HasId && b.HasX && b.HasY)
                {
                    fingers.Add(new FingerLinkCap(lc, b.XMin, b.XMax, b.YMin, b.YMax, b.HasTip, b.HasConf));
                }
            }

            if (fingers.Count == 0)
            {
                return null;
            }

            ownershipTransferred = true;
            return new TouchpadDeviceCaps(pp, reportId, hidCaps.InputReportByteLength, hasContactCount, hasScanTime, hasClickButton, fingers);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                Marshal.FreeHGlobal(pp);
            }
        }
    }

    private IntPtr HandleMouseHook(HookThreadSession session, int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed && Volatile.Read(ref _hookGeneration) == session.Generation)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                // Fast-path: 99.99% of mouse moves skip marshalling completely when no scrollbar drag is pending.
                if (_policy.HasPendingDrag)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    if ((info.flags & NativeMethods.LLMHF_INJECTED) == 0)
                    {
                        IntPtr scrolledRoot = _policy.EvaluatePointerMove(
                            new PhysicalPoint(info.pt.X, info.pt.Y),
                            Environment.TickCount64);
                        if (scrolledRoot != IntPtr.Zero && _isTrackedWindow(scrolledRoot))
                        {
                            DispatchScrollDetected(scrolledRoot);
                        }
                    }
                }
            }
            else if (msg is NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL)
            {
                // Accept both physical and injected wheel events so Navigator's own scroll tool fades marks too.
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                short delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                if (delta != 0)
                {
                    IntPtr root = ResolveWheelTargetRootWindow(info.pt);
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
                // Ignore injected clicks so Navigator's own click tools near window edges never fade marks.
                if ((info.flags & NativeMethods.LLMHF_INJECTED) == 0)
                {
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
                            dpiScale,
                            scrollbarConfirmed: false);
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                if (_policy.HasPendingDrag)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    if ((info.flags & NativeMethods.LLMHF_INJECTED) == 0)
                    {
                        PointerUpEvaluation eval = _policy.EvaluatePointerUpDetailed(
                            new PhysicalPoint(info.pt.X, info.pt.Y),
                            Environment.TickCount64);
                        if (eval.Kind == PointerUpOutcomeKind.ScrollConfirmed
                            && eval.RootHwnd != IntPtr.Zero
                            && _isTrackedWindow(eval.RootHwnd))
                        {
                            DispatchScrollDetected(eval.RootHwnd);
                        }
                        else if (eval.Kind == PointerUpOutcomeKind.NeedsScrollbarConfirmation
                                 && eval.RootHwnd != IntPtr.Zero
                                 && _isTrackedWindow(eval.RootHwnd))
                        {
                            DispatchScrollbarTrackClickConfirmation(eval.RootHwnd, eval.DownPoint, eval.IsVerticalTrack);
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(session.LocalMouseHook, nCode, wParam, lParam);
    }

    private void DispatchScrollbarTrackClickConfirmation(IntPtr rootHwnd, PhysicalPoint downPoint, bool isVerticalTrack)
    {
        // Confirm off the hook thread that a real scrollbar sits under the click so toolbar/menu/status-bar clicks
        // inside the edge band never fade marks; custom scrollbars without UIA/Win32 exposure stay drag-only.
        ThreadPool.UnsafeQueueUserWorkItem(state =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var (hwnd, pt, isVert) = ((IntPtr, PhysicalPoint, bool))state!;
                if (!_isTrackedWindow(hwnd))
                {
                    return;
                }

                if (IsScrollbarConfirmedAtPhysicalPoint(hwnd, pt, isVert)
                    && _policy.ConfirmScrollbarTrackClick(hwnd, Environment.TickCount64))
                {
                    _onWindowScrolled(hwnd);
                }
            }
            catch
            {
                // Never propagate exceptions onto the thread pool.
            }
        }, (rootHwnd, downPoint, isVerticalTrack));
    }

    private static bool IsScrollbarConfirmedAtPhysicalPoint(IntPtr rootHwnd, PhysicalPoint pt, bool isVertical)
    {
        var winPt = new NativeMethods.POINT { X = pt.X, Y = pt.Y };
        IntPtr hitHwnd = NativeMethods.WindowFromPoint(winPt);
        if (NativeMethods.HasVisibleNativeScrollbarAtPoint(hitHwnd, winPt, isVertical)
            || NativeMethods.HasVisibleNativeScrollbarAtPoint(rootHwnd, winPt, isVertical))
        {
            return true;
        }

        try
        {
            AutomationElement? el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
            if (el is null)
            {
                return false;
            }

            ControlType ct = el.Current.ControlType;
            if (ct == ControlType.ScrollBar || ct == ControlType.Thumb)
            {
                return true;
            }

            if (ct == ControlType.Button)
            {
                AutomationElement? parent = TreeWalker.RawViewWalker.GetParent(el);
                if (parent is not null && parent.Current.ControlType == ControlType.ScrollBar)
                {
                    return true;
                }
            }
        }
        catch
        {
            // UIA unavailable or cross-process element gone: fall back to drag-only (do not falsely fade).
        }

        return false;
    }

    private void DispatchScrollDetected(IntPtr rootHwnd)
    {
        // Always dispatch off the critical WH_MOUSE_LL / Raw Input hook thread so UI work can never stall mouse input.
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
