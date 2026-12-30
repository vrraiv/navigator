using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

/// <summary>
/// Pure, screen-free unit tests for Phase 5b fade-on-scroll policy (signed decaying wheel/touchpad
/// totals, per-window cooldown, physical + injected PageUp/PageDown keys, WinEvent native scrollbars,
/// live scrollbar-band drags, track clicks, DPI-scaled scrollbar bands, and model-facing scroll-fade
/// messaging). Never installs OS hooks or reads the real desktop.
/// </summary>
public sealed class Phase5ScrollDismissTests
{
    private static readonly IntPtr WinA = new(0x1111);
    private static readonly IntPtr WinB = new(0x2222);
    private static readonly ScreenScaleMap Map1080p = new(0, 0, 1920, 1080, 1408, 792);

    [Fact]
    public void ScrollDismissPolicy_WheelUsesSignedDecaySoSpacedNudgesAddUpAndBackAndForthCancels()
    {
        var policy = new ScrollDismissPolicy();

        // Standard mouse wheel detent (120 or -120) triggers immediately.
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1000));

        // Three small nudges of -40 spaced 800 ms apart (a full mouse notch over 1.6s) MUST add up and trigger.
        Assert.False(policy.EvaluateWheel(WinB, -40, nowMs: 1000));
        Assert.False(policy.EvaluateWheel(WinB, -40, nowMs: 1800));
        Assert.True(policy.EvaluateWheel(WinB, -40, nowMs: 2600));

        // Alternating back-and-forth touchpad micro-jitter (+25, -25, +25, -25) has ~0 net movement and must NOT trigger.
        Assert.False(policy.EvaluateWheel(WinA, +25, nowMs: 4000));
        Assert.False(policy.EvaluateWheel(WinA, -25, nowMs: 4100));
        Assert.False(policy.EvaluateWheel(WinA, +25, nowMs: 4200));
        Assert.False(policy.EvaluateWheel(WinA, -25, nowMs: 4300));
        Assert.False(policy.EvaluateWheel(WinA, +25, nowMs: 4400));
        Assert.False(policy.EvaluateWheel(WinA, -25, nowMs: 4500));

        // Scroll slightly down (-60) then immediately back up (+60): net is ~0, marks stay.
        Assert.False(policy.EvaluateWheel(WinA, -60, nowMs: 5000));
        Assert.False(policy.EvaluateWheel(WinA, +60, nowMs: 5100));

        // Widely spaced tiny accidental brushes (-20 every 10 seconds) decay and never cross threshold.
        Assert.False(policy.EvaluateWheel(WinB, -20, nowMs: 10_000));
        Assert.False(policy.EvaluateWheel(WinB, -20, nowMs: 20_000));
        Assert.False(policy.EvaluateWheel(WinB, -20, nowMs: 30_000));
        Assert.False(policy.EvaluateWheel(WinB, -20, nowMs: 40_000));
    }

    [Fact]
    public void ScrollDismissPolicy_WheelTracksVerticalAndHorizontalAxesIndependently()
    {
        var policy = new ScrollDismissPolicy();

        // A horizontal wiggle does not cancel a vertical scroll accumulation.
        Assert.False(policy.EvaluateWheel(WinA, -55, nowMs: 1000, isHorizontal: false));
        Assert.False(policy.EvaluateWheel(WinA, +55, nowMs: 1050, isHorizontal: true));
        Assert.True(policy.EvaluateWheel(WinA, -55, nowMs: 1100, isHorizontal: false));

        // Horizontal scroll triggers independently after cooldown.
        Assert.False(policy.EvaluateWheel(WinA, +50, nowMs: 2000, isHorizontal: true));
        Assert.True(policy.EvaluateWheel(WinA, +50, nowMs: 2100, isHorizontal: true));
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
    public void KillSwitchAndPolicy_HandleBothPhysicalAndInjectedPageKeys()
    {
        // Physical PageDown/PageUp while pinned annotations are active -> emit scroll key.
        Assert.True(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: false, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5));
        Assert.True(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageUp, isKeyDown: true, isInjected: false, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5));

        // Injected PageDown/PageUp (e.g., Navigator's own press_key) -> also emit scroll key!
        Assert.True(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5));
        Assert.True(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageUp, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5));

        // Alt+PageDown, idle (no pinned marks), key-up, and non-scroll keys stay ignored.
        Assert.False(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: true, altDown: true, pushToTalkVk: 0xA5));
        Assert.False(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: false, altDown: false, pushToTalkVk: 0xA5));
        Assert.False(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: false, isInjected: true, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5));
        Assert.False(KillSwitchService.ShouldEmitScrollKey(0x28, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: 0xA5)); // Down arrow

        // If user bound physical PTT to PageDown, physical press defers to PTT while injected press still fades.
        Assert.False(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: false, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: (uint)ScrollDismissPolicy.VkPageDown));
        Assert.True(KillSwitchService.ShouldEmitScrollKey((uint)ScrollDismissPolicy.VkPageDown, isKeyDown: true, isInjected: true, pinnedAnnotationsActive: true, altDown: false, pushToTalkVk: (uint)ScrollDismissPolicy.VkPageDown));

        // Key-chord parser for press_key tool.
        Assert.True(ScrollDismissPolicy.TryParseScrollKey("pagedown", out int vk1, out bool alt1));
        Assert.Equal(ScrollDismissPolicy.VkPageDown, vk1);
        Assert.False(alt1);

        Assert.True(ScrollDismissPolicy.TryParseScrollKey("Shift+PgUp", out int vk2, out bool alt2));
        Assert.Equal(ScrollDismissPolicy.VkPageUp, vk2);
        Assert.False(alt2);

        Assert.True(ScrollDismissPolicy.TryParseScrollKey("Alt+PageDown", out int vk3, out bool alt3));
        Assert.Equal(ScrollDismissPolicy.VkPageDown, vk3);
        Assert.True(alt3);

        Assert.False(ScrollDismissPolicy.TryParseScrollKey("Down", out _, out _));
        Assert.False(ScrollDismissPolicy.TryParseScrollKey("Space", out _, out _));
        Assert.False(ScrollDismissPolicy.TryParseScrollKey("End", out _, out _));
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
    public void ScrollDismissPolicy_ScrollbarBandFadesLiveOnMoveCatchesTrackClicksAndScalesWithDpi()
    {
        var policy = new ScrollDismissPolicy();
        var winRect = new PhysicalRect(100, 80, 1000, 760); // Right = 1100, Bottom = 840

        // 1. Text selection inside content area -> NOT recorded as scrollbar drag.
        Assert.False(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(500, 300)));
        Assert.False(policy.HasPendingDrag);
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerMove(new PhysicalPoint(500, 360), nowMs: 1000));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(500, 420), nowMs: 1050));

        // 2. Live vertical thumb drag inside right scrollbar band fades DURING EvaluatePointerMove (before button release!).
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 240)));
        Assert.True(policy.HasPendingDrag);
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerMove(new PhysicalPoint(1084, 248), nowMs: 2000)); // 8px < 16px
        Assert.Equal(WinA, policy.EvaluatePointerMove(new PhysicalPoint(1085, 260), nowMs: 2020));        // 20px >= 16px -> fades live!
        Assert.False(policy.HasPendingDrag);
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1086, 400), nowMs: 2400));   // release is clean no-op

        // 3. Unconfirmed bare click inside edge band (e.g. browser menu/extension button or status bar) does NOT fade blindly —
        // it returns NeedsScrollbarConfirmation so the caller verifies a real scrollbar exists (drag-only fallback otherwise).
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300), dpiScale: 1.0, scrollbarConfirmed: false));
        PointerUpEvaluation unconfirmedClick = policy.EvaluatePointerUpDetailed(new PhysicalPoint(1084, 300), nowMs: 3000);
        Assert.Equal(PointerUpOutcomeKind.NeedsScrollbarConfirmation, unconfirmedClick.Kind);
        Assert.Equal(WinA, unconfirmedClick.RootHwnd);
        Assert.True(unconfirmedClick.IsVerticalTrack);

        // EvaluatePointerUp convenience method never triggers on an unconfirmed bare click.
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300), dpiScale: 1.0, scrollbarConfirmed: false));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1084, 300), nowMs: 3010));

        // Confirmed scrollbar track click (either via ConfirmScrollbarTrackClick or scrollbarConfirmed: true) triggers cleanly and respects cooldown.
        Assert.True(policy.ConfirmScrollbarTrackClick(WinA, nowMs: 3020));
        Assert.False(policy.ConfirmScrollbarTrackClick(WinA, nowMs: 3100)); // inside 350ms cooldown
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300), dpiScale: 1.0, scrollbarConfirmed: true));
        Assert.Equal(WinA, policy.EvaluatePointerUp(new PhysicalPoint(1084, 300), nowMs: 3500));

        // 4. Horizontal window-resize drag starting near right border cancels pending drag on move so release does NOT trigger.
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1095, 300)));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerMove(new PhysicalPoint(1125, 302), nowMs: 4000)); // dx=30, dy=2 -> cancelled
        Assert.False(policy.HasPendingDrag);
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1095, 300), nowMs: 4100));   // even returning inside band stays cancelled

        // 5. Off-axis resize drag without intermediate move event is still ignored on release.
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1095, 300)));
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerUp(new PhysicalPoint(1155, 304), nowMs: 5000));

        // 6. Aborted track click (down in vertical band, released out in page content) -> ignored.
        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300)));
        Assert.Equal(PointerUpOutcomeKind.None, policy.EvaluatePointerUpDetailed(new PhysicalPoint(900, 320), nowMs: 6000).Kind);

        // 7. Horizontal scrollbar track click (confirmed) & live drag (drag-only works even when unconfirmed) on WinB inside bottom band.
        Assert.True(policy.RecordPointerDown(WinB, winRect, new PhysicalPoint(400, 824), dpiScale: 1.0, scrollbarConfirmed: true));
        Assert.Equal(WinB, policy.EvaluatePointerUp(new PhysicalPoint(401, 824), nowMs: 7000));
        Assert.True(policy.RecordPointerDown(WinB, winRect, new PhysicalPoint(400, 824), dpiScale: 1.0, scrollbarConfirmed: false));
        Assert.Equal(WinB, policy.EvaluatePointerMove(new PhysicalPoint(424, 825), nowMs: 7500));

        // 8. High DPI (200% on 4K): scrollbar band scales from 36 DIPs to 72 physical px, and drag threshold from 16 to 32 px.
        var bigWinRect = new PhysicalRect(0, 0, 2000, 1400); // Right = 2000
        var pointAt55FromRight = new PhysicalPoint(1945, 500); // 55px from right: outside 100% band (36px), inside 200% band (72px)
        Assert.False(policy.RecordPointerDown(WinA, bigWinRect, pointAt55FromRight, dpiScale: 1.0));
        Assert.True(policy.RecordPointerDown(WinA, bigWinRect, pointAt55FromRight, dpiScale: 2.0));
        // At 200% DPI, 20px drag is still below the 32px scaled threshold; 36px triggers live!
        Assert.Equal(IntPtr.Zero, policy.EvaluatePointerMove(new PhysicalPoint(1945, 520), nowMs: 8000));
        Assert.Equal(WinA, policy.EvaluatePointerMove(new PhysicalPoint(1945, 536), nowMs: 8020));

        // 9. Tiny window (< 200x140 DIPs) -> ignored.
        Assert.False(policy.RecordPointerDown(WinA, new PhysicalRect(0, 0, 150, 100), new PhysicalPoint(140, 60)));
    }

    [Fact]
    public void ScrollDismissPolicy_ForgetWindowAndClearResetPendingStateAndCooldown()
    {
        var policy = new ScrollDismissPolicy();
        var winRect = new PhysicalRect(100, 80, 1000, 760);

        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1000));
        Assert.False(policy.EvaluateWheel(WinA, -120, nowMs: 1050)); // in cooldown

        Assert.True(policy.RecordPointerDown(WinA, winRect, new PhysicalPoint(1084, 300)));
        Assert.True(policy.HasPendingDrag);

        policy.ForgetWindow(WinA);
        Assert.False(policy.HasPendingDrag);
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1060)); // cooldown cleared for WinA

        policy.Clear();
        Assert.True(policy.EvaluateWheel(WinA, -120, nowMs: 1070));
    }

    [Fact]
    public void ScrollDismissPolicy_PrecisionTouchpadSerialAndParallelTwoFingerScrollFadesWhileIgnoringTapsPinchAndOneFinger()
    {
        var policy = new ScrollDismissPolicy();
        IntPtr devSerial = new(0x7001);
        IntPtr devParallel = new(0x7002);

        // 1. One-finger pointer movement never triggers (nor invokes target window lookup).
        int resolveCalls = 0;
        IntPtr ResolveA() { resolveCalls++; return WinA; }
        Assert.Equal(IntPtr.Zero, policy.EvaluateTouchpadPacket(devSerial, 1, 100, [new(0, 0.30, 0.30, true, true)], 1000, ResolveA));
        Assert.Equal(IntPtr.Zero, policy.EvaluateTouchpadPacket(devSerial, 1, 180, [new(0, 0.30, 0.60, true, true)], 1010, ResolveA));
        Assert.Equal(0, resolveCalls);

        // 2. Serial/hybrid Precision Touchpad (like ELAN1201: ContactCount=2 on packet 1, ContactCount=0 on packet 2):
        // Frame 1 establishes 2 fingers at Y=0.30.
        Assert.False(policy.EvaluateTouchpadPacket(devSerial, WinA, 2, 200, [new(0, 0.35, 0.30, true, true)], 2000));
        Assert.False(policy.EvaluateTouchpadPacket(devSerial, WinA, 0, 200, [new(1, 0.55, 0.30, true, true)], 2000));
        // Frame 2 moves both fingers down +0.020 (< 0.035 threshold).
        Assert.False(policy.EvaluateTouchpadPacket(devSerial, WinA, 2, 280, [new(0, 0.35, 0.32, true, true)], 2010));
        Assert.False(policy.EvaluateTouchpadPacket(devSerial, WinA, 0, 280, [new(1, 0.55, 0.32, true, true)], 2010));
        // Frame 3 moves both fingers down another +0.020 (total +0.040 >= 0.035) -> triggers WinA on packet 2!
        Assert.False(policy.EvaluateTouchpadPacket(devSerial, WinA, 2, 360, [new(0, 0.35, 0.34, true, true)], 2020));
        Assert.True(policy.EvaluateTouchpadPacket(devSerial, WinA, 0, 360, [new(1, 0.55, 0.34, true, true)], 2020));

        // 3. Two-finger tap (tiny 0.004 settle then lift) on parallel Precision Touchpad -> ignored.
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 400, [new(0, 0.40, 0.40, true, true), new(1, 0.60, 0.40, true, true)], 3000));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 480, [new(0, 0.402, 0.403, true, true), new(1, 0.602, 0.403, true, true)], 3010));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 560, [new(0, 0.402, 0.403, false, true), new(1, 0.602, 0.403, false, true)], 3040));

        // 4. Symmetric pinch-to-zoom (fingers spread +0.20 apart around a stationary center) -> ignored!
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 600, [new(0, 0.45, 0.50, true, true), new(1, 0.55, 0.50, true, true)], 4000));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 680, [new(0, 0.35, 0.50, true, true), new(1, 0.65, 0.50, true, true)], 4010));

        // 5. Back-and-forth two-finger wiggle (+0.02, -0.02, +0.02, -0.02) cancels out -> ignored.
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 700, [new(0, 0.40, 0.50, true, true), new(1, 0.60, 0.50, true, true)], 5000));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 780, [new(0, 0.40, 0.52, true, true), new(1, 0.60, 0.52, true, true)], 5020));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 860, [new(0, 0.40, 0.50, true, true), new(1, 0.60, 0.50, true, true)], 5040));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 940, [new(0, 0.40, 0.52, true, true), new(1, 0.60, 0.52, true, true)], 5060));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 1020, [new(0, 0.40, 0.50, true, true), new(1, 0.60, 0.50, true, true)], 5080));

        // 6. Three-finger desktop swipe -> ignored (activeCount == 3 resets two-finger tracker).
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 3, 1100, [new(0, 0.30, 0.40, true, true), new(1, 0.50, 0.40, true, true), new(2, 0.70, 0.40, true, true)], 6000));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 3, 1180, [new(0, 0.30, 0.70, true, true), new(1, 0.50, 0.70, true, true), new(2, 0.70, 0.70, true, true)], 6010));

        // 7. Horizontal two-finger scroll on parallel touchpad -> triggers WinB cleanly!
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 1200, [new(0, 0.40, 0.50, true, true), new(1, 0.50, 0.50, true, true)], 7000));
        Assert.True(policy.EvaluateTouchpadPacket(devParallel, WinB, 2, 1280, [new(0, 0.45, 0.50, true, true), new(1, 0.55, 0.50, true, true)], 7010));

        // 8. Low-confidence palm contact is ignored.
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinA, 2, 1300, [new(0, 0.40, 0.50, true, true), new(1, 0.50, 0.50, true, false)], 8000));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinA, 2, 1380, [new(0, 0.40, 0.70, true, true), new(1, 0.50, 0.70, true, false)], 8010));

        // 9. Clickpad press-and-drag (thumb holding physical button + second finger dragging) is ignored while buttonDown=true,
        // and resets prior two-finger baseline so releasing the button does not falsely jump-trigger.
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinA, 2, 1400, [new(0, 0.30, 0.85, true, true), new(1, 0.55, 0.40, true, true)], 9000, buttonDown: true));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinA, 2, 1480, [new(0, 0.30, 0.85, true, true), new(1, 0.55, 0.65, true, true)], 9020, buttonDown: true));
        Assert.False(policy.EvaluateTouchpadPacket(devParallel, WinA, 2, 1560, [new(0, 0.30, 0.85, true, true), new(1, 0.55, 0.66, true, true)], 9040, buttonDown: false));
    }

    [Fact]
    public void ScrollDismissPolicy_ForegroundWindowSwitchFadesOtherWindowsWhileKeepingSelfOwnedPopupsAndTaskbar()
    {
        IntPtr popupOwnedByA = new(0x3333);
        IntPtr selfNavHwnd = new(0x4444);
        IntPtr taskbarHwnd = new(0x5555);
        IntPtr altTabHwnd = new(0x6666);

        // Selecting the anchored window itself keeps its marks.
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, WinA, WinA, isNewForegroundSelfProcess: false, "Chrome_WidgetWin_1"));

        // Focusing Navigator itself (e.g., to type a follow-up) keeps marks.
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, selfNavHwnd, selfNavHwnd, isNewForegroundSelfProcess: true, "HwndWrapper[Navigator;;]"));

        // Opening a popup/menu/dialog owned by WinA keeps WinA's marks.
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, popupOwnedByA, WinA, isNewForegroundSelfProcess: false, "Chrome_WidgetWin_2"));

        // Touching the taskbar, system tray overflow, Win32 popup menu, or Alt+Tab switcher keeps marks.
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, taskbarHwnd, taskbarHwnd, isNewForegroundSelfProcess: false, "Shell_TrayWnd"));
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, taskbarHwnd, taskbarHwnd, isNewForegroundSelfProcess: false, "NotifyIconOverflowWindow"));
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, altTabHwnd, altTabHwnd, isNewForegroundSelfProcess: false, "XamlExplorerHostIslandWindow"));
        Assert.False(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, popupOwnedByA, popupOwnedByA, isNewForegroundSelfProcess: false, "#32768"));

        // Selecting another external window (e.g., Windows Terminal or another app) fades WinA's marks!
        Assert.True(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, WinB, WinB, isNewForegroundSelfProcess: false, "CASCADIA_HOSTING_WINDOW_CLASS"));

        // Selecting the bare Desktop (Progman / WorkerW) fades WinA's marks too.
        Assert.True(ScrollDismissPolicy.ShouldFadeAnchoredWindowOnForegroundChange(
            WinA, WinB, WinB, isNewForegroundSelfProcess: false, "Progman"));
    }

    [Fact]
    public void ModelPromptToolSchemasAndConnectorErrorsMentionScrollFade()
    {
        string sysText = ClaudeAgentClient.BuildCachedSystemBlocks(1408, 792)[0]!["text"]!.GetValue<string>();
        Assert.Contains("fade automatically when their window scrolls", sysText, StringComparison.OrdinalIgnoreCase);

        JsonArray tools = ClaudeAgentClient.BuildCachedToolsArray(1408, 792);
        string singleDesc = tools.First(t => t?["name"]?.GetValue<string>() == "draw_annotation")!["description"]!.GetValue<string>();
        string batchDesc = tools.First(t => t?["name"]?.GetValue<string>() == "draw_annotations")!["description"]!.GetValue<string>();
        Assert.Contains("scroll", singleDesc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fade automatically when their window scrolls", batchDesc, StringComparison.OrdinalIgnoreCase);

        // Connector referencing a mark that faded on scroll reports a scroll-aware error.
        JsonObject missingConn = JsonNode.Parse("""
        {
          "marks": [
            { "style": "connector", "from_mark": "old-mark", "x": 500, "y": 240 }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult missingRes = AnnotationBatchPlanner.ParseBatchAnnotations(missingConn, Map1080p, currentPinnedCount: 0);
        Assert.False(missingRes.Success);
        Assert.Contains("faded when its window scrolled", missingRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentController_PressKeyPageDownFadesMarksAndToolResultsMentionScrollFade()
    {
        var overlay = new ScrollRecordingOverlay();
        var capturedToolResults = new List<string>();
        int apiCalls = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(reqBody =>
        {
            apiCalls++;
            if (apiCalls >= 2)
            {
                capturedToolResults.Add(reqBody);
            }

            return apiCalls switch
            {
                1 => """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_pin",
                    "name": "draw_annotations",
                    "input": {
                      "marks": [
                        { "id": "p1", "style": "box", "x": 140, "y": 140, "width": 200, "height": 60, "label": "First" }
                      ]
                    }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 50 }
                }
                """,
                2 => """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_alt_pgdn",
                    "name": "press_key",
                    "input": { "key": "Alt+PageDown" }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """,
                3 => """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_pgdn",
                    "name": "press_key",
                    "input": { "key": "pagedown" }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """,
                _ => """
                {
                  "id": "m4", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Scrolled." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """
            };
        }));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new ScrollStubUia(WinA),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(WinA, "chrome", "Chrome_WidgetWin_1", "Guide - Google Chrome", false, false)));

        await controller.RunAsync("Highlight then page down", dryRun: false, WinA, CancellationToken.None);

        Assert.Equal(4, apiCalls);
        // draw_annotations tool result told the model that anchored marks fade automatically when their window scrolls.
        Assert.Contains("fade automatically when their window scrolls", capturedToolResults[0], StringComparison.OrdinalIgnoreCase);

        // Alt+PageDown did NOT trigger fade; bare pagedown DID trigger fade for WinA!
        Assert.Single(overlay.ScrollKeyNotifications);
        Assert.Equal((WinA, ScrollDismissPolicy.VkPageDown, false), overlay.ScrollKeyNotifications[0]);
    }

    [Fact]
    public async Task AgentController_FollowUpTurnReportsZeroPinnedMarksAfterScrollFade()
    {
        // Pure helper branches:
        Assert.Equal(string.Empty, AgentController.BuildPinnedAnnotationStatusLine(0, 0, hadPinnedAnnotationsInThread: false));
        Assert.Contains("5/24 (highest step #3)", AgentController.BuildPinnedAnnotationStatusLine(5, 5, hadPinnedAnnotationsInThread: true, highestStepNumber: 3));
        Assert.Contains("2/24 (3 earlier mark(s) faded on scroll/window switch or were cleared", AgentController.BuildPinnedAnnotationStatusLine(2, 5, hadPinnedAnnotationsInThread: true));
        Assert.Contains("0 (all previous marks are gone", AgentController.BuildPinnedAnnotationStatusLine(0, 5, hadPinnedAnnotationsInThread: true));
        Assert.Contains("0 (no marks are currently visible", AgentController.BuildPinnedAnnotationStatusLine(0, 0, hadPinnedAnnotationsInThread: true));

        // End-to-end follow-up turn in the same thread after user scrolls marks away:
        var overlay = new ScrollRecordingOverlay();
        var capturedRequests = new List<string>();
        int apiCalls = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(reqBody =>
        {
            apiCalls++;
            capturedRequests.Add(reqBody);
            return apiCalls switch
            {
                1 => """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_pin",
                    "name": "draw_annotations",
                    "input": {
                      "marks": [
                        { "id": "p1", "style": "highlight", "x": 140, "y": 140, "width": 200, "height": 40, "label": "Intro" },
                        { "id": "p2", "style": "highlight", "x": 140, "y": 220, "width": 200, "height": 40, "label": "Body" }
                      ]
                    }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 50 }
                }
                """,
                2 => """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "end_turn",
                  "content": [{ "type": "text", "text": "Highlighted 2 sections." }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """,
                _ => """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "end_turn",
                  "content": [{ "type": "text", "text": "Saw 0 marks remain." }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """
            };
        }));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new ScrollStubUia(WinA),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(WinA, "msedge", "Chrome_WidgetWin_1", "History - Edge", false, false)));

        // Run 1: pins 2 highlights.
        await controller.RunAsync("explain this page with highlights", dryRun: false, WinA, CancellationToken.None);
        Assert.Equal(2, overlay.ModelPinnedAnnotationCount);
        Assert.Contains("Pinned annotations currently on screen: 2/24", capturedRequests[1]);

        // Between runs, user scrolls the window -> highlights fade out cleanly (0 pinned remain).
        overlay.NotifyForegroundScrollKey(WinA, ScrollDismissPolicy.VkPageDown, altDown: false);
        Assert.Equal(0, overlay.ModelPinnedAnnotationCount);

        // Run 2 (follow-up in the same thread): Navigator MUST inform the model that 0 marks remain!
        await controller.RunAsync("explain this page with highlights", dryRun: false, WinA, CancellationToken.None);
        Assert.Equal(3, apiCalls);
        Assert.Contains("Pinned annotations currently on screen: 0 (all previous marks are gone", capturedRequests[2]);
    }

    private sealed class ScrollRecordingOverlay : IOverlayPresenter
    {
        public List<AnnotationSpec> PinnedSpecs { get; } = new();
        public List<(IntPtr Hwnd, int Vk, bool Alt)> ScrollKeyNotifications { get; } = new();
        public int PersistentAnnotationCount => PinnedSpecs.Count;
        public int ModelPinnedAnnotationCount => PinnedSpecs.Count(s => !s.IsSystemOwned);
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }

        public void NotifyForegroundScrollKey(IntPtr foregroundRootHwnd, int virtualKey, bool altDown)
        {
            ScrollKeyNotifications.Add((foregroundRootHwnd, virtualKey, altDown));
            if (!altDown && virtualKey is ScrollDismissPolicy.VkPageUp or ScrollDismissPolicy.VkPageDown)
            {
                PinnedSpecs.RemoveAll(s => !s.IsSystemOwned && s.AnchorWindowHandle == foregroundRootHwnd);
            }
        }

        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() => PinnedSpecs.Clear();
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
        public void ShowAnnotation(AnnotationSpec spec)
        {
            if (spec.Persist) PinnedSpecs.Add(spec);
        }
        public void ShowAnnotations(IReadOnlyList<AnnotationSpec> specs, bool clearExisting = false)
        {
            if (clearExisting) PinnedSpecs.RemoveAll(s => !s.IsSystemOwned);
            foreach (var s in specs) ShowAnnotation(s);
        }
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() { }
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class FixedProbe(WindowProbeInfo info) : IWindowProbe
    {
        public WindowProbeInfo GetForeground() => info;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => info;
    }

    private sealed class ScrollStubUia(IntPtr targetHwnd) : IUiAutomationService
    {
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => targetHwnd;
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredWindow, CancellationToken ct) =>
            Task.FromResult(new ForegroundUiContext
            {
                SnapshotId = 1,
                TargetWindowHandle = targetHwnd,
                WindowTitle = "Guide - Google Chrome",
                ProcessName = "chrome"
            });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, "", "", false, IntPtr.Zero, "none"));
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect expectedBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(false, null, "none"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) => Task.FromResult<FocusedUiSummary?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, "", "", Rect.Empty, false));
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
