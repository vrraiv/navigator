using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class UxPolishTests
{
    [Fact]
    public void DoneToolSchema_ExposesNeedsUserActionAndHighlightBoundsWithoutUntrustedBadgeLabel()
    {
        JsonArray tools = ClaudeAgentClient.BuildCachedToolsArray(1408, 792, includeInteractiveArtifactTools: false);
        JsonObject doneTool = tools
            .Select(t => t!.AsObject())
            .Single(t => t["name"]?.GetValue<string>() == "done");

        JsonObject schema = doneTool["input_schema"]!.AsObject();
        JsonObject props = schema["properties"]!.AsObject();
        JsonArray required = schema["required"]!.AsArray();

        Assert.Single(required);
        Assert.Equal("summary", required[0]!.GetValue<string>());
        Assert.NotNull(props["needs_user_action"]);
        Assert.NotNull(props["highlight_element_id"]);
        Assert.NotNull(props["highlight_snapshot_id"]);
        Assert.NotNull(props["highlight_x"]);
        Assert.NotNull(props["highlight_y"]);
        Assert.NotNull(props["highlight_width"]);
        Assert.NotNull(props["highlight_height"]);
        Assert.Null(props["highlight_label"]);
    }

    [Fact]
    public async Task DoneWithNeedsUserAction_PinsClampedHighlightEmitsOsAttributionAndPreservesGoal()
    {
        string responseJson = """
        {
          "id": "msg_login_1",
          "type": "message",
          "role": "assistant",
          "model": "claude-haiku-5-5",
          "stop_reason": "tool_use",
          "content": [
            {
              "type": "tool_use",
              "id": "t_done",
              "name": "done",
              "input": {
                "summary": "Please sign in to your Manulife account, then click Done — Continue.",
                "needs_user_action": true,
                "highlight_x": 400,
                "highlight_y": 200,
                "highlight_width": 320,
                "highlight_height": 220
              }
            }
          ],
          "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 60 }
        }
        """;

        var overlay = new RecordingOverlay();
        var states = new List<AgentRunState>();
        UserActionHandoff? handoff = null;

        using var client = new ClaudeAgentClient(new StubResponseHandler(_ => responseJson));
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.StateChanged += (state, _, _) => states.Add(state);
        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Open Manulife claims", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(handoff);
        Assert.Equal("Open Manulife claims", handoff!.OriginalInstruction);
        Assert.Equal("Chrome", handoff.TargetAppName);
        // Browser window titles are page-controlled (document.title) so they are omitted from the heading.
        Assert.Null(handoff.TargetWindowTitle);
        Assert.Equal("Your turn", handoff.HighlightLabel);
        Assert.NotNull(handoff.HighlightAnnotationId);
        Assert.StartsWith("handoff-", handoff.HighlightAnnotationId!, StringComparison.Ordinal);

        Assert.Equal(AgentRunState.NeedsUserAction, states[^1]);

        AnnotationSpec pinned = Assert.Single(overlay.Annotations);
        Assert.Equal(handoff.HighlightAnnotationId, pinned.Id);
        Assert.Equal(AnnotationStyle.Box, pinned.Style);
        Assert.True(pinned.Persist);
        Assert.Equal(OverlayAccent.Annotation, pinned.Accent);
        Assert.Equal("Your turn", pinned.Label);

        var toast = Assert.Single(overlay.Toasts);
        Assert.Equal("PAUSED IN CHROME", toast.Title);
    }

    [Fact]
    public async Task ContinueAfterHandoff_PreservesOriginalGoalAndSurvivesIdleTimeout()
    {
        var requestBodies = new List<string>();
        int call = 0;
        var handler = new StubResponseHandler(body =>
        {
            requestBodies.Add(body);
            call++;
            return call == 1
                ? """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "done", "input": { "summary": "Sign in first.", "needs_user_action": true } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """
                : """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t2", "name": "done", "input": { "summary": "Enter 2FA code.", "needs_user_action": true } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """;
        });

        var handoffs = new List<UserActionHandoff>();
        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", ThreadIdleResetMinutes = 15, OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(),
            InputService.CreateSuppressed(),
            new RecordingOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.UserActionNeeded += h => handoffs.Add(h);

        await controller.RunAsync("Open Manulife claims", dryRun: false, IntPtr.Zero, CancellationToken.None);
        Assert.Single(handoffs);

        // Simulate 30 idle minutes while the user was finding their password/2FA code.
        controller.SetThreadLastActivityForTest(DateTimeOffset.UtcNow.AddMinutes(-30));

        string continuePrompt = UserActionHandoff.BuildContinueInstruction(handoffs[0].OriginalInstruction);
        await controller.RunAsync(continuePrompt, dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, requestBodies.Count);
        JsonObject req2 = JsonNode.Parse(requestBodies[1])!.AsObject();
        JsonArray msgs2 = req2["messages"]!.AsArray();
        // Thread was preserved (not reset): Turn 1 user + Turn 1 assistant + Turn 2 follow-up user = 3 messages.
        Assert.Equal(3, msgs2.Count);
        Assert.Contains("Open Manulife claims", requestBodies[1], StringComparison.Ordinal);

        // Second handoff must keep the clean original goal without double-prefixing.
        Assert.Equal(2, handoffs.Count);
        Assert.Equal("Open Manulife claims", handoffs[1].OriginalInstruction);
        Assert.Equal(
            UserActionHandoff.ContinuePrefix + "Open Manulife claims",
            UserActionHandoff.BuildContinueInstruction(handoffs[1].OriginalInstruction));
    }

    [Fact]
    public async Task DismissingPendingUserAction_ReEnablesIdleThreadReset()
    {
        var requestBodies = new List<string>();
        var handler = new StubResponseHandler(body =>
        {
            requestBodies.Add(body);
            return """
            {
              "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
              "content": [{ "type": "tool_use", "id": "t1", "name": "done", "input": { "summary": "Sign in first.", "needs_user_action": true } }],
              "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", ThreadIdleResetMinutes = 15, OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(),
            InputService.CreateSuppressed(),
            new RecordingOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        await controller.RunAsync("First task", dryRun: false, IntPtr.Zero, CancellationToken.None);
        controller.ClearPendingUserAction();
        controller.SetThreadLastActivityForTest(DateTimeOffset.UtcNow.AddMinutes(-30));

        await controller.RunAsync("Brand new task", dryRun: false, IntPtr.Zero, CancellationToken.None);

        JsonObject req2 = JsonNode.Parse(requestBodies[1])!.AsObject();
        Assert.Single(req2["messages"]!.AsArray());
    }

    [Fact]
    public async Task DoneWithHighlightElementId_ResolvesLiveBoundsForHandoffBox()
    {
        string responseJson = """
        {
          "id": "msg_login_el",
          "type": "message",
          "role": "assistant",
          "model": "claude-haiku-5-5",
          "stop_reason": "tool_use",
          "content": [
            {
              "type": "tool_use",
              "id": "t_done",
              "name": "done",
              "input": {
                "summary": "Enter your verification code to continue.",
                "needs_user_action": true,
                "highlight_element_id": 7,
                "highlight_snapshot_id": 1
              }
            }
          ],
          "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 60 }
        }
        """;

        var overlay = new RecordingOverlay();
        UserActionHandoff? handoff = null;
        var expectedBounds = new Rect(640, 320, 280, 44);

        using var client = new ClaudeAgentClient(new StubResponseHandler(_ => responseJson));
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(resolvedElementId: 7, resolvedBounds: expectedBounds, resolvedIsPassword: false),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Sign in", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(handoff);
        AnnotationSpec pinned = Assert.Single(overlay.Annotations);
        Assert.Equal(640, pinned.PhysicalX);
        Assert.Equal(320, pinned.PhysicalY);
        Assert.Equal(280, pinned.PhysicalWidth);
        Assert.Equal(44, pinned.PhysicalHeight);
        Assert.Equal("Your turn", pinned.Label);
    }

    [Fact]
    public async Task SensitiveFieldSkipped_RecentSkipReverifiesLiveBoundsAndPromotesDone()
    {
        int turn = 0;
        var handler = new StubResponseHandler(_ =>
        {
            turn++;
            return turn == 1
                ? """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "type_into_element", "input": { "element_id": 3, "snapshot_id": 1, "text": "hunter2" } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """
                : """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t2", "name": "done", "input": { "summary": "Please enter your password to finish logging in." } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """;
        });

        var overlay = new RecordingOverlay();
        var states = new List<AgentRunState>();
        UserActionHandoff? handoff = null;
        var pwBounds = new Rect(500, 410, 260, 38);

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(resolvedElementId: 3, resolvedBounds: pwBounds, resolvedIsPassword: true),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.StateChanged += (state, _, _) => states.Add(state);
        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Log me in", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, turn);
        Assert.NotNull(handoff);
        Assert.Equal(AgentRunState.NeedsUserAction, states[^1]);
        AnnotationSpec pinned = Assert.Single(overlay.Annotations);
        Assert.Equal(500, pinned.PhysicalX);
        Assert.Equal(410, pinned.PhysicalY);
        Assert.Equal(260, pinned.PhysicalWidth);
        Assert.Equal(38, pinned.PhysicalHeight);
        Assert.Equal("Enter password", pinned.Label);
    }

    [Fact]
    public async Task SensitiveFieldMovedBeforeDone_PromotesBannerButDropsStaleHighlight()
    {
        int turn = 0;
        var handler = new StubResponseHandler(_ =>
        {
            turn++;
            return turn == 1
                ? """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "type_into_element", "input": { "element_id": 3, "snapshot_id": 1, "text": "hunter2" } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """
                : """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t2", "name": "done", "input": { "summary": "Please enter your password." } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """;
        });

        var overlay = new RecordingOverlay();
        UserActionHandoff? handoff = null;
        int resolveCalls = 0;
        var uia = new StubLoginUia(
            resolvedElementId: 3,
            resolvedBoundsProvider: () =>
            {
                resolveCalls++;
                // First resolve (during skip): y=410; second resolve (at done): page scrolled 120px away.
                return resolveCalls == 1
                    ? new Rect(500, 410, 260, 38)
                    : new Rect(500, 290, 260, 38);
            },
            resolvedIsPassword: true);

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            uia,
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Log me in", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(handoff);
        Assert.Null(handoff!.HighlightAnnotationId);
        Assert.Empty(overlay.Annotations);
    }

    [Fact]
    public async Task StaleSensitiveFieldFromEarlierTurn_DoesNotPromoteLaterUnrelatedDone()
    {
        int turn = 0;
        var handler = new StubResponseHandler(_ =>
        {
            turn++;
            return turn switch
            {
                1 => """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "type_into_element", "input": { "element_id": 3, "snapshot_id": 1, "text": "hunter2" } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """,
                2 => """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t2", "name": "wait", "input": { "duration_ms": 200, "reason": "Checking page" } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """,
                _ => """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t3", "name": "done", "input": { "summary": "Finished checking another tab." } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """
            };
        });

        var overlay = new RecordingOverlay();
        var states = new List<AgentRunState>();
        UserActionHandoff? handoff = null;

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(resolvedElementId: 3, resolvedBounds: new Rect(500, 410, 260, 38), resolvedIsPassword: true),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.StateChanged += (state, _, _) => states.Add(state);
        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Check account", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(3, turn);
        Assert.Null(handoff);
        Assert.Equal(AgentRunState.Idle, states[^1]);
        Assert.Empty(overlay.Annotations);
    }

    [Fact]
    public void ClampHighlightPhysicalRect_ClampsToDisplayAndTargetWindowAndDropsOffScreen()
    {
        var display = new Rect(0, 0, 1920, 1080);
        var window = new Rect(200, 100, 800, 600);

        // Oversized rect spanning beyond both display and window clamps cleanly to the window.
        Rect? clampedBoth = AgentController.ClampHighlightPhysicalRect(new Rect(-100, -50, 3000, 2000), display, window);
        Assert.NotNull(clampedBoth);
        Assert.Equal(window, clampedBoth!.Value);

        // Completely off-screen rect is dropped.
        Assert.Null(AgentController.ClampHighlightPhysicalRect(new Rect(2500, 200, 300, 200), display, window));

        // Rect on-screen but outside the target window is dropped.
        Assert.Null(AgentController.ClampHighlightPhysicalRect(new Rect(1200, 200, 300, 200), display, window));

        // Display-only clamp trims overhang cleanly.
        Rect? dispOnly = AgentController.ClampHighlightPhysicalRect(new Rect(1700, 900, 500, 400), display);
        Assert.NotNull(dispOnly);
        Assert.Equal(new Rect(1700, 900, 220, 180), dispOnly!.Value);
    }

    [Fact]
    public void UserActionHandoff_FormatBannerHeading_UsesOsAppAndNonBrowserWindow()
    {
        Assert.Equal(
            "PAUSED IN EXCEL · Book1 - Excel",
            UserActionHandoff.FormatBannerHeading("Excel", "Book1 - Excel"));
        Assert.Equal(
            "PAUSED IN CHROME",
            UserActionHandoff.FormatBannerHeading("Chrome", null));
        Assert.Equal(
            "PAUSED — MANUAL STEP",
            UserActionHandoff.FormatBannerHeading(null, null));
    }

    [Fact]
    public async Task OrdinaryDone_DoesNotTriggerUserActionHandoff()
    {
        string responseJson = """
        {
          "id": "msg_ok",
          "type": "message",
          "role": "assistant",
          "model": "claude-haiku-5-5",
          "stop_reason": "tool_use",
          "content": [
            { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Opened the document." } }
          ],
          "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
        }
        """;

        var overlay = new RecordingOverlay();
        var states = new List<AgentRunState>();
        UserActionHandoff? handoff = null;

        using var client = new ClaudeAgentClient(new StubResponseHandler(_ => responseJson));
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubLoginUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedBrowserProbe());

        controller.StateChanged += (state, _, _) => states.Add(state);
        controller.UserActionNeeded += h => handoff = h;

        await controller.RunAsync("Open document", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Null(handoff);
        Assert.Equal(AgentRunState.Idle, states[^1]);
        Assert.Empty(overlay.Annotations);
        Assert.Equal("Done", Assert.Single(overlay.Toasts).Title);
    }

    private sealed class RecordingOverlay : IOverlayPresenter
    {
        public List<AnnotationSpec> Annotations { get; } = [];
        public List<(string Title, string Message, OverlayAccent Accent, int DurationMs)> Toasts { get; } = [];
        public int PersistentAnnotationCount => Annotations.Count(a => a.Persist);
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }
        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() => Annotations.RemoveAll(a => a.Persist);
        public void RemovePersistentAnnotation(string id) => Annotations.RemoveAll(a => a.Id == id);
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) =>
            Toasts.Add((title, message, accent, durationMs));
        public void ShowAnnotation(AnnotationSpec spec) => Annotations.Add(spec);
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() { }
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class FixedBrowserProbe : IWindowProbe
    {
        private static readonly WindowProbeInfo Chrome = new(new IntPtr(202), "chrome", "Chrome_WidgetWin_1", "Sign in - Google Chrome", false, false);
        public WindowProbeInfo GetForeground() => Chrome;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => Chrome;
    }

    private sealed class StubLoginUia(
        int? resolvedElementId = null,
        Rect? resolvedBounds = null,
        bool resolvedIsPassword = false,
        Func<Rect?>? resolvedBoundsProvider = null) : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext
            {
                SnapshotId = 1,
                ProcessName = "chrome",
                WindowTitle = "Sign in - Google Chrome",
                Elements = []
            });

        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct)
        {
            Rect? bounds = resolvedBoundsProvider is not null ? resolvedBoundsProvider() : resolvedBounds;
            if (resolvedElementId.HasValue && elementId == resolvedElementId.Value && bounds is { } b)
            {
                return Task.FromResult(new ResolvedLiveElement(
                    Success: true,
                    IsOccluded: false,
                    PhysicalClickX: (int)(b.Left + b.Width / 2),
                    PhysicalClickY: (int)(b.Top + b.Height / 2),
                    LivePhysicalBounds: b,
                    ElementLabel: resolvedIsPassword ? "Password" : "Verification code",
                    ControlType: "Edit",
                    IsEditable: true,
                    TargetWindowHwnd: new IntPtr(202),
                    ErrorOrOcclusionReason: string.Empty,
                    IsPassword: resolvedIsPassword));
            }

            return Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, "", "", false, IntPtr.Zero, "Not found"));
        }

        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect clickedLivePhysicalBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(new FocusedUiSummary { ControlType = "Edit", Name = "Email", IsEditable = true });
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, "Pane", "", Rect.Empty, false));
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }
}
