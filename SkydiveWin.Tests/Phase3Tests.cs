using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase3Tests
{
    [Theory]
    [InlineData("Anthropic API HTTP 429 (TooManyRequests): rate_limit_error at https://api.anthropic.com/v1/messages", "busy")]
    [InlineData("Anthropic API HTTP 400 (BadRequest): invalid_request_error", "couldn't process")]
    [InlineData("Anthropic API HTTP 401 (Unauthorized): authentication_error", "key")]
    [InlineData("ANTHROPIC_API_KEY is not set. Export ANTHROPIC_API_KEY in your environment.", "key")]
    [InlineData("Anthropic API HTTP 529 (Overloaded): overloaded_error", "unavailable")]
    [InlineData("Target window is running as Administrator, so Windows UIPI blocks non-elevated SendInput.", "administrator")]
    [InlineData("Win32 SendInput failed (error 5, struct size 40).", "Could not interact")]
    public void UserFacingFormatter_SanitizesTechnicalErrorsAndRemovesEndpoints(string raw, string expectedKeyword)
    {
        string sanitized = UserFacingFormatter.SanitizeErrorMessage(raw);
        Assert.Contains(expectedKeyword, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HTTP", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UIPI", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SendInput", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UserFacingFormatter_DoesNotMisclassifyTimingsAsHttp500()
    {
        string msg = UserFacingFormatter.SanitizeErrorMessage("Action paused after 1500ms while window moved.");
        Assert.DoesNotContain("temporarily unavailable", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1500ms", msg);
    }

    [Theory]
    [InlineData("Password", true)]
    [InlineData("Enter Passcode", true)]
    [InlineData("API Key", true)]
    [InlineData("Subject", false)]
    [InlineData("Search", false)]
    public void UserFacingFormatter_DetectsSensitiveInputLabels(string label, bool expectedSensitive)
    {
        Assert.Equal(expectedSensitive, UserFacingFormatter.IsSensitiveInputLabel(label));
    }

    [Theory]
    [InlineData("RightAlt", "Right Alt")]
    [InlineData("LeftAlt", "Left Alt")]
    [InlineData("CapsLock", "Caps Lock")]
    [InlineData("Ctrl+Alt+S", "Ctrl+Alt+S")]
    public void UserFacingFormatter_FormatsHotkeysCleanly(string raw, string expected)
    {
        Assert.Equal(expected, UserFacingFormatter.FormatHotkeyForDisplay(raw));
    }

    [Fact]
    public void WindowAnchorTracker_ComputesExactDeltaAndPerItemBaseline()
    {
        var (dx, dy) = WindowAnchorTracker.ComputeAnchorDelta(100, 200, 240, 150);
        Assert.Equal(140, dx);
        Assert.Equal(-50, dy);

        // Pin A when window delta is (0, 0), drag window +300px right, pin B at baseline (300, 0), then nudge +1px:
        // A must translate +301px; B must translate +1px (NOT jump +301px!).
        var itemA = WindowAnchorTracker.ComputeItemTranslation(301, 0, itemBaselineDeltaX: 0, itemBaselineDeltaY: 0);
        var itemB = WindowAnchorTracker.ComputeItemTranslation(301, 0, itemBaselineDeltaX: 300, itemBaselineDeltaY: 0);
        Assert.Equal((301, 0), itemA);
        Assert.Equal((1, 0), itemB);
    }

    [Fact]
    public void TokenUsageSnapshot_ComputesTokensPerSecondAndCacheHitRatio()
    {
        var usage = TokenUsageSnapshot.Zero
            .Add(addInput: 200, addOutput: 150, addCacheWrite: 800, addCacheRead: 0, addCostUsd: 0.0002, turnDurationMs: 2000)
            .Add(addInput: 200, addOutput: 120, addCacheWrite: 0, addCacheRead: 800, addCostUsd: 0.0001, turnDurationMs: 1500)
            .AddFastPath();

        Assert.Equal(2, usage.TurnCount);
        Assert.Equal(1, usage.FastPathCount);
        Assert.Equal(80.0, usage.LastTurnTokensPerSecond, precision: 2);
        Assert.Equal(270.0 / 3.5, usage.AverageTokensPerSecond, precision: 2);
        Assert.Equal(0.4, usage.CacheHitRatio, precision: 4);
    }

    [Theory]
    [InlineData(0, "Waiting for you")]
    [InlineData(180, "Cancels in 3:00")]
    [InlineData(125, "Cancels in 2:05")]
    [InlineData(45, "Cancels in 45s")]
    public void ApprovalWindow_FormatsMinuteAndSecondCountdownsCleanly(int seconds, string expected)
    {
        Assert.Equal(expected, ApprovalWindow.FormatCountdown(seconds));
    }

    [Fact]
    public void AppSettings_DefaultSplitApprovalPolicy_NoTimeoutForScriptsAndThreeMinForSendGuard()
    {
        var defaults = new AppSettings();
        Assert.Equal(0, defaults.ApprovalTimeoutSeconds);
        Assert.Equal(180, defaults.SendGuardTimeoutSeconds);
    }

    [Theory]
    [InlineData("highlight", true, false, AnnotationStyle.Highlight)]
    [InlineData("arrow", false, false, AnnotationStyle.Arrow)]
    [InlineData("spotlight", true, false, AnnotationStyle.Spotlight)]
    [InlineData("callout", false, true, AnnotationStyle.Callout)]
    [InlineData(null, false, true, AnnotationStyle.Callout)]
    [InlineData(null, true, false, AnnotationStyle.Box)]
    [InlineData(null, false, false, AnnotationStyle.Target)]
    public void AgentController_ParsesAnnotationStylesCleanly(string? style, bool hasSize, bool hasBody, AnnotationStyle expected)
    {
        Assert.Equal(expected, AgentController.ParseAnnotationStyle(style, hasSize, hasBody));
    }

    [Fact]
    public void ClaudeAgentClient_ExposesPhase3AnnotationSchemaAndClearTool()
    {
        var tools = ClaudeAgentClient.BuildCachedToolsArray(1408, 792);
        Assert.Equal(22, tools.Count);

        var drawTool = tools.First(t => t?["name"]?.GetValue<string>() == "draw_annotation")!.AsObject();
        var props = drawTool["input_schema"]!["properties"]!.AsObject();
        Assert.NotNull(props["style"]);
        Assert.NotNull(props["persist"]);
        Assert.NotNull(props["body"]);
        Assert.NotNull(props["from_x"]);
        Assert.NotNull(props["from_y"]);
        Assert.NotNull(props["anchor_to_window"]);

        Assert.Contains(tools, t => t?["name"]?.GetValue<string>() == "clear_annotations");
    }

    [Fact]
    public async Task AgentController_PinnedCalloutAndClearAnnotations_EmitCleanActivityAndRouteToOverlay()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_p3_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    {
                      "type": "tool_use",
                      "id": "t_ann",
                      "name": "draw_annotation",
                      "input": {
                        "x": 200,
                        "y": 150,
                        "width": 300,
                        "height": 80,
                        "style": "callout",
                        "color": "amber",
                        "label": "Revenue Outlier",
                        "body": "Q4 jumped 42% compared to the prior three quarters.",
                        "persist": true,
                        "anchor_to_window": true
                      }
                    }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 45 }
                }
                """;
            }

            if (callNum == 2)
            {
                return """
                {
                  "id": "msg_p3_2",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_clr", "name": "clear_annotations", "input": {} }
                  ],
                  "usage": { "input_tokens": 520, "output_tokens": 20 }
                }
                """;
            }

            return """
            {
              "id": "msg_p3_3",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Highlighted the Q4 outlier and cleared it." } }
              ],
              "usage": { "input_tokens": 540, "output_tokens": 25 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var overlay = new Phase3OverlaySpy();
        var activities = new List<string>();

        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new Phase3FakeCapture(),
            new Phase3FakeUia(),
            new InputService(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test");

        controller.ActivityMessage += activities.Add;

        await controller.RunAsync("Highlight the outlier", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Single(overlay.Annotations);
        var spec = overlay.Annotations[0];
        Assert.Equal(AnnotationStyle.Callout, spec.Style);
        Assert.True(spec.Persist);
        Assert.Equal("Revenue Outlier", spec.Label);
        Assert.Contains("42%", spec.Body);
        Assert.Equal(1, overlay.ClearPersistentCalls);

        // Visible activity stream must stay plain English — no model IDs, pixel coordinates, or UIA snapshot tags
        Assert.NotEmpty(activities);
        Assert.DoesNotContain(activities, a => a.Contains("claude-haiku", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(activities, a => a.Contains("Snap #", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(activities, a => a.Contains("physical (", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(activities, a => a.Contains("Revenue Outlier"));
    }

    [Fact]
    public async Task AgentController_WithSelectedRegion_AttachesNativeCropImageAndModelBoundsOnTurn1()
    {
        var capturedPayloads = new List<JsonObject>();
        var handler = new StubHttpHandler(reqBody =>
        {
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());
            return """
            {
              "id": "msg_reg",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Summarized the selected chart." } }
              ],
              "usage": { "input_tokens": 700, "output_tokens": 30 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var overlay = new Phase3OverlaySpy();
        var capture = new Phase3FakeCapture();

        var region = new SelectedScreenRegion(
            PhysicalLeft: 400,
            PhysicalTop: 200,
            PhysicalWidth: 600,
            PhysicalHeight: 300,
            CropFrame: null, // Deferred fresh capture at Turn 1
            AnchorWindowHandle: IntPtr.Zero,
            WindowTitle: "Quarterly Report");

        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            capture,
            new Phase3FakeUia(),
            new InputService(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Summarize this chart", dryRun: false, IntPtr.Zero, CancellationToken.None, region);

        Assert.Single(capturedPayloads);
        Assert.Equal(2, capture.CapturedMaps.Count); // 1 full-screen frame + 1 fresh region crop on Turn 1
        Assert.Equal((400, 200, 600, 300), (capture.CapturedMaps[1].OriginX, capture.CapturedMaps[1].OriginY, capture.CapturedMaps[1].PhysicalWidth, capture.CapturedMaps[1].PhysicalHeight));
        var turn1Content = capturedPayloads[0]["messages"]!.AsArray()[0]!["content"]!.AsArray();
        var imageBlocks = turn1Content.Where(b => b?["type"]?.GetValue<string>() == "image").ToList();
        Assert.Equal(2, imageBlocks.Count); // Full-screen frame + fresh high-res selected region crop

        // The user's request is the last block; Navigator's status and the screen content come just before it.
        Assert.StartsWith(TrustBoundary.UserRequestMarker, turn1Content[^1]!["text"]!.GetValue<string>());
        string promptText = turn1Content[^2]!["text"]!.GetValue<string>();
        Assert.Contains("User-selected focus area", promptText);
        Assert.Equal(1, overlay.ClearSelectedRegionCalls);
    }

    [Fact]
    public async Task AgentController_ErrorToolResultWithFreshScreenshot_NeverPlacesImageInsideIsErrorToolResult()
    {
        int callNum = 0;
        var capturedPayloads = new List<JsonObject>();

        var handler = new StubHttpHandler(reqBody =>
        {
            callNum++;
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());

            if (callNum == 1)
            {
                // click_element #99 fails (is_error=true) AND requests a fresh screenshot.
                return """
                {
                  "id": "msg_err_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_bad", "name": "click_element", "input": { "element_id": 99, "snapshot_id": 1 } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_err_2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Recovered cleanly after occluded click." } }
              ],
              "usage": { "input_tokens": 550, "output_tokens": 25 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new Phase3FakeCapture(),
            new Phase3FakeUia(),
            new InputService(),
            new Phase3OverlaySpy(),
            client,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Click occluded button", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, capturedPayloads.Count);
        var turn2Content = capturedPayloads[1]["messages"]!.AsArray()[2]!["content"]!.AsArray();

        // First block is the is_error=true tool_result: must contain ONLY text (no image blocks inside it!)
        var errToolResult = turn2Content[0]!.AsObject();
        Assert.True(errToolResult["is_error"]?.GetValue<bool>());
        Assert.DoesNotContain("\"type\":\"image\"", errToolResult["content"]!.ToJsonString());

        // Fresh screenshot + observation are sibling blocks after the error tool_result
        Assert.True(turn2Content.Count >= 3);
        Assert.Equal("image", turn2Content[1]!["type"]?.GetValue<string>());
        Assert.Equal("text", turn2Content[2]!["type"]?.GetValue<string>());
    }

    private sealed class Phase3OverlaySpy : IOverlayPresenter
    {
        public List<AnnotationSpec> Annotations { get; } = new();
        public int ClearPersistentCalls { get; private set; }
        public int ClearSelectedRegionCalls { get; private set; }
        public int PersistentAnnotationCount => Annotations.Count(a => a.Persist);
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }

        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() => ClearPersistentCalls++;
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
        public void ShowAnnotation(AnnotationSpec spec) => Annotations.Add(spec);
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() => ClearSelectedRegionCalls++;
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class Phase3FakeCapture : IScreenCaptureService
    {
        private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
        public List<ScreenScaleMap> CapturedMaps { get; } = new();
        public ScreenScaleMap GetCurrentScaleMap() => _map;
        public void ResetDiffBaseline() { }
        public void CommitDiffBaseline(ScreenCaptureFrame frame) { }
        public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true) => CaptureRegion(_map, updateBaseline, true);
        public ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true)
        {
            CapturedMaps.Add(scaleMap);
            return new()
            {
                JpegBytes = encodeJpeg ? [0xFF, 0xD8] : [],
                Base64Jpeg = encodeJpeg ? "/9g=" : "",
                BgraPixels = new byte[16],
                NativeBgraPixels = new byte[16],
                ScaleMap = scaleMap,
                DiffFromPrevious = 1.0
            };
        }
        public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame) =>
            new()
            {
                JpegBytes = [0xFF, 0xD8],
                Base64Jpeg = "/9g=",
                BgraPixels = frame.BgraPixels,
                NativeBgraPixels = frame.NativeBgraPixels,
                ScaleMap = frame.ScaleMap,
                DiffFromPrevious = frame.DiffFromPrevious
            };
        public Task<DriftCheckResult> EvaluatePreClickDriftAsync(ScreenCaptureFrame decisionFrame, int targetPhysicalX, int targetPhysicalY, CancellationToken ct) =>
            Task.FromResult(new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));
        public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null) =>
            new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", PhysicalLeft = 0, PhysicalTop = 0, PhysicalWidth = desiredPhysicalWidth, PhysicalHeight = desiredPhysicalHeight, ModelLeft = 0, ModelTop = 0, ModelRight = 200, ModelBottom = 150 };
        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));
        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
    }

    private sealed class Phase3FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "chrome", WindowTitle = "Quarterly Report", Elements = [] });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, string.Empty, string.Empty, false, IntPtr.Zero, "Not found"));
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect clickedLivePhysicalBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) => Task.FromResult<FocusedUiSummary?>(null);
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, string.Empty, string.Empty, Rect.Empty, false));
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<string, string> _fn;
        public StubHttpHandler(Func<string, string> fn) => _fn = fn;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_fn(body), Encoding.UTF8, "application/json") };
        }
    }
}
