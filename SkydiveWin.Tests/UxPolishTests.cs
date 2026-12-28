using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class UxPolishTests
{
    [Fact]
    public void DoneToolSchema_ExposesNeedsUserActionAndHighlightFieldsWithSummaryOnlyRequired()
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
        Assert.NotNull(props["highlight_label"]);
    }

    [Fact]
    public async Task DoneWithNeedsUserAction_PinsHighlightEmitsWaitingStateAndRaisesHandoff()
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
                "highlight_height": 220,
                "highlight_label": "Sign in here"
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
        Assert.Contains("sign in", handoff!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Sign in here", handoff.HighlightLabel);
        Assert.NotNull(handoff.HighlightAnnotationId);
        Assert.StartsWith("handoff-", handoff.HighlightAnnotationId!, StringComparison.Ordinal);

        Assert.Equal(AgentRunState.NeedsUserAction, states[^1]);

        AnnotationSpec pinned = Assert.Single(overlay.Annotations);
        Assert.Equal(handoff.HighlightAnnotationId, pinned.Id);
        Assert.Equal(AnnotationStyle.Box, pinned.Style);
        Assert.True(pinned.Persist);
        Assert.Equal(OverlayAccent.Annotation, pinned.Accent);
        Assert.Equal("Sign in here", pinned.Label);
        Assert.True(pinned.PhysicalWidth > 200);
        Assert.True(pinned.PhysicalHeight > 150);

        var toast = Assert.Single(overlay.Toasts);
        Assert.Equal("Your turn", toast.Title);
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
                "highlight_snapshot_id": 1,
                "highlight_label": "Enter 2FA code"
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
        Assert.Equal("Enter 2FA code", pinned.Label);
    }

    [Fact]
    public async Task SensitiveFieldSkipped_AutomaticallyTriggersUserActionHandoffEvenWithoutFlag()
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
        Assert.Equal("Your turn", Assert.Single(overlay.Toasts).Title);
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
        bool resolvedIsPassword = false) : IUiAutomationService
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
            if (resolvedElementId.HasValue && elementId == resolvedElementId.Value && resolvedBounds is { } b)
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
