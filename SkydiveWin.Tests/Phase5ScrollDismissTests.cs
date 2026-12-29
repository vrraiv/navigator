using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

/// <summary>
/// Pure, screen-free unit tests for Phase 5b fade-on-scroll policy (mouse wheel, precision touchpad
/// jitter accumulation, cooldown deduplication, PageUp/PageDown keys, WinEvent native scrollbars,
/// and scrollbar-band drags). Never installs OS hooks or reads the real desktop.
/// </summary>
public sealed class Phase5ScrollDismissTests
{
    private static readonly IntPtr WinA = new(0x1111);
    private static readonly IntPtr WinB = new(0x2222);

    [Fact]
    public void ScrollDismissPolicy_WheelThresholdAbsorbsTouchpadJitterAndTriggersOnRealScroll()
    {
        var policy = new ScrollDismissPolicy();

        // Standard mouse wheel detent (120 or -120) triggers immediately.
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1000));

        // Precision touchpad micro-jitters on WinB below threshold (90) do not trigger...
        Assert.False(policy.EvaluateWheel(WinB, -25, nowMs: 1000));
        Assert.False(policy.EvaluateWheel(WinB, -35, nowMs: 1120));
        // ...until cumulative motion within 600 ms crosses 90.
        Assert.True(policy.EvaluateWheel(WinB, -35, nowMs: 1240));

        // After quiet gap > WheelAccumulationWindowMs (600 ms), tiny isolated jitters reset and do not add up.
        Assert.False(policy.EvaluateWheel(WinB, -40, nowMs: 2000));
        Assert.False(policy.EvaluateWheel(WinB, -40, nowMs: 2800)); // 800 ms gap resets accumulator
        Assert.False(policy.EvaluateWheel(WinB, -40, nowMs: 3600)); // 800 ms gap resets accumulator
    }

    [Fact]
    public void ScrollDismissPolicy_EnforcesPerWindowCooldownWithoutBlockingOtherWindows()
    {
        var policy = new ScrollDismissPolicy();

        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 5000));
        // Duplicate burst events on WinA within 350 ms cooldown (wheel, PageDown, native VSCROLL) are suppressed.
        Assert.False(policy.EvaluateWheel(WinA, -120, nowMs: 5100));
        Assert.False(policy.EvaluateScrollKey(WinA, ScrollDismissPolicy.VkPageDown, altDown: false, nowMs: 5150));
        Assert.False(policy.EvaluateNativeScrollEvent(WinA, ScrollDismissPolicy.ObjIdVScroll, nowMs: 5200));

        // Different window WinB is unaffected by WinA's cooldown.
        Assert.True(policy.EvaluateWheel(WinB, -120, nowMs: 5100));

        // Once 350 ms cooldown expires, WinA can trigger again.
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 5360));
    }

    [Fact]
    public void ScrollDismissPolicy_ScrollKeysTriggerOnlyForPageUpAndPageDownWithoutAlt()
    {
        var policy = new ScrollDismissPolicy();

        // Typing / cursor keys never trigger fade.
        Assert.False(policy.EvaluateScrollKey(WinA, 0x20, altDown: false, nowMs: 1000)); // Space
        Assert.False(policy.EvaluateScrollKey(WinA, 0x1B, altDown: false, nowMs: 1010)); // Escape
        Assert.False(policy.EvaluateScrollKey(WinA, 0x28, altDown: false, nowMs: 1020)); // Down Arrow

        // Alt+PageDown is ignored.
        Assert.False(policy.EvaluateScrollKey(WinA, ScrollDismissPolicy.VkPageDown, altDown: true, nowMs: 1030));

        // Bare PageDown and PageUp trigger cleanly (respecting cooldown).
        Assert.True(policy.EvaluateScrollKey(WinA, ScrollDismissPolicy.VkPageDown, altDown: false, nowMs: 1040));
        Assert.True(policy.EvaluateScrollKey(WinA, ScrollDismissPolicy.VkPageUp, altDown: false, nowMs: 1500));
    }

    [Fact]
    public void ScrollDismissPolicy_NativeScrollEventsMatchOnlyVScrollAndHScroll()
    {
        var policy = new ScrollDismissPolicy();

        Assert.False(policy.EvaluateNativeScrollEvent(WinA, 0, nowMs: 1000));  // OBJID_WINDOW
        Assert.False(policy.EvaluateNativeScrollEvent(WinA, -4, nowMs: 1010)); // OBJID_CLIENT
        Assert.True(policy.EvaluateNativeScrollEvent(WinA, ScrollDismissPolicy.ObjIdVScroll, nowMs: 1020));
        Assert.True(policy.EvaluateNativeScrollEvent(WinB, ScrollDismissPolicy.ObjIdHScroll, nowMs: 1020));
    }

    [Fact]
    public void ScrollDismissPolicy_ScrollbarBandDragCatchesCustomScrollbarsAndIgnoresContentSelectionOrWindowResize()
    {
        var policy = new ScrollDismissPolicy();
        var winRect = new PhysicalRect(100, 80, 1000, 760); // Right = 1100, Bottom = 840

        // 1. Text selection inside content area -> NOT recorded as scrollbar drag.
        Assert.False(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(500, 300)));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(500, 420), nowMs: 1000));

        // 2. Vertical scrollbar drag inside right 42px strip (x = 1084, down -> up 80px) -> triggers WinA!
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 240)));
        Assert.Equal(WinA, policy.EvaluatePointerUp(new PhysicalPoint(1086, 320), nowMs: 2000));

        // 3. Horizontal window-resize drag starting near right border (dx=60, dy=4) -> ignored (not vertical scroll!).
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1095, 300)));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1155, 304), nowMs: 3000));

        // 4. Tiny click inside vertical scrollbar strip (dy=5 < 16px) -> ignored.
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300)));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1084, 305), nowMs: 4000));

        // 5. Horizontal scrollbar drag inside bottom 34px strip (y = 824, dx = 90) -> triggers WinB!
        Assert.True(policy.RecordPointerDown(WinB, winRect, new PhysicalPoint(400, 824)));
        Assert.Equal(WinB, policy.EvaluatePointerUp(new PhysicalPoint(490, 826), nowMs: 5000));

        // 6. Tiny window (< 200x140) -> ignored.
        Assert.False(policy.RecordPointerDown(WinA, new PhysicalRect(0, 0, 150, 100), new PhysicalPoint(140, 60)));
    }

    [Fact]
    public void ScrollDismissPolicy_ForgetWindowAndClearResetPendingStateAndCooldown()
    {
        var policy = new ScrollDismissPolicy();

        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1000));
        Assert.False(policy.EvaluateWheel(WinA, -120, nowMs: 1050)); // in cooldown

        policy.ForgetWindow(WinA);
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1060)); // cooldown cleared for WinA

        policy.Clear();
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1070));
    }
}
