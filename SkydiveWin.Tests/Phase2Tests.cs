using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase2Tests
{
    [Theory]
    [InlineData("Enter", true)]
    [InlineData("Return", true)]
    [InlineData("Ctrl+Enter", true)]
    [InlineData("Control+Return", true)]
    [InlineData("Alt+S", true)] // Outlook send shortcut
    [InlineData("Shift+Enter", false)] // newline in chat apps
    [InlineData("Alt+Enter", false)] // Properties dialog
    [InlineData("Win+Enter", false)] // Windows Narrator
    [InlineData("Ctrl+S", false)] // Save, not send
    [InlineData("Tab", false)]
    [InlineData("Ctrl+L", false)]
    [InlineData("Escape", false)]
    public void SendGuardPolicy_ClassifiesSendKeyCombosAccurately(string combo, bool expected)
    {
        Assert.Equal(expected, SendGuardPolicy.IsSendKeyCombo(combo));
    }

    [Fact]
    public void SendGuardPolicy_DetectsSendButtonClicksWithinUiaBounds()
    {
        var ui = new ForegroundUiContext
        {
            ProcessName = "discord",
            WindowTitle = "#general - Discord",
            Elements =
            [
                new UiElementInfo { Id = 1, Name = "Send", ControlType = "Button", X = 1200, Y = 800, Width = 60, Height = 30 },
                new UiElementInfo { Id = 2, Name = "Cancel", ControlType = "Button", X = 1100, Y = 800, Width = 60, Height = 30 }
            ]
        };

        Assert.True(SendGuardPolicy.IsSendButtonClick(ui, 1220, 815, out string btn));
        Assert.Equal("Send", btn);
        Assert.False(SendGuardPolicy.IsSendButtonClick(ui, 1120, 815, out _));
    }

    [Fact]
    public void TrayIconService_ParsesRegisterHotKeySpecs()
    {
        Assert.True(TrayIconService.TryParseHotKey("Ctrl+Alt+Space", out uint mods, out uint vk));
        Assert.NotEqual(0u, mods);
        Assert.Equal((uint)0x20, vk);
        Assert.False(TrayIconService.TryParseHotKey("Space", out _, out _)); // requires modifier
    }

    [Theory]
    [InlineData("slack", "#general - Slack", true)]
    [InlineData("discord", "Discord", true)]
    [InlineData("olk", "Compose - Outlook", true)]
    [InlineData("outlook.exe", "RE: Q4 Budget", true)]
    [InlineData("ms-teams", "Chat | Microsoft Teams", true)]
    [InlineData("chrome", "Inbox (4) - user@example.com - Gmail - Google Chrome", true)]
    [InlineData("msedge", "Slack | Engineering - Microsoft Edge", true)]
    [InlineData("chrome", "GitHub - vrraiv/navigator - Google Chrome", false)]
    [InlineData("notepad", "notes.txt - Notepad", false)]
    [InlineData("explorer", "Desktop", false)]
    public void SendGuardPolicy_DetectsMailAndChatProcessesAndBrowserTabs(
        string processName,
        string windowTitle,
        bool expected)
    {
        bool matched = SendGuardPolicy.IsMessagingContext(processName, windowTitle, out string context);
        Assert.Equal(expected, matched);
        if (expected)
        {
            Assert.False(string.IsNullOrWhiteSpace(context));
        }
    }

    [Fact]
    public async Task AgentController_FastPath_ShowsToastAndUsesZeroApiCalls()
    {
        int apiCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            apiCalls++;
            return "{}";
        });

        using var client = new ClaudeAgentClient(handler);
        var overlay = new RecordingOverlayPresenter();
        var controller = new AgentController(
            new AppSettings(),
            new FakeCapture(),
            new FakeUia("notepad", "Untitled"),
            new InputService(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Pause Spotify!", dryRun: true, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(0, apiCalls);
        Assert.Single(overlay.Toasts);
        Assert.Equal("Preview Only", overlay.Toasts[0].Title);
    }

    [Fact]
    public async Task AgentController_PressEnterInDiscord_TriggersSendGuardApprovalAndRespectsDenial()
    {
        int callNum = 0;
        var capturedPayloads = new List<JsonObject>();
        var handler = new StubHttpHandler(reqBody =>
        {
            callNum++;
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());

            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_send_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_enter", "name": "press_key", "input": { "key": "Enter" } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_send_2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Kept message as draft." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 25 }
            }
            """;
        });

        ApprovalRequest? seenApproval = null;
        var approval = new StubApproval(req =>
        {
            seenApproval = req;
            return new ApprovalDecision(false, "Test deny send");
        });

        using var client = new ClaudeAgentClient(handler);
        var overlay = new RecordingOverlayPresenter();
        var controller = new AgentController(
            new AppSettings { GateMessagingSend = true },
            new FakeCapture(),
            new FakeUia("discord", "#general - Discord"),
            new InputService(),
            overlay,
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new NoWindowInFront());

        await controller.RunAsync("Send message", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenApproval);
        Assert.Contains("send", seenApproval!.Title, StringComparison.OrdinalIgnoreCase);
        Assert.False(seenApproval.IsReversible);
        Assert.Equal("Send this in Discord?", seenApproval.Title);
        Assert.Equal("Enter", seenApproval.RawCommand);

        // Tool result reports denial back to Claude, and overlay received HUD + Done toast + HideActionHud
        var tr = capturedPayloads[1]["messages"]!.AsArray()[2]!["content"]!.AsArray()[0]!.AsObject();
        Assert.True(tr["is_error"]?.GetValue<bool>());
        Assert.Contains("User denied", tr["content"]!.ToJsonString());
        Assert.NotEmpty(overlay.HudMessages);
        Assert.True(overlay.HideHudCount >= 1);
        Assert.Contains(overlay.Toasts, t => t.Title == "Done");
    }

    [Fact]
    public async Task AgentController_PressEnterInGmailChromeTab_TriggersSendGuardApproval()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_g1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_ctrl_enter", "name": "press_key", "input": { "key": "Ctrl+Enter" } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_g2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Stopped before sending email." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        ApprovalRequest? seenApproval = null;
        var approval = new StubApproval(req =>
        {
            seenApproval = req;
            return new ApprovalDecision(false, "Denied");
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { GateMessagingSend = true },
            new FakeCapture(),
            new FakeUia("chrome", "Compose - Gmail - Google Chrome"),
            new InputService(),
            new RecordingOverlayPresenter(),
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new NoWindowInFront());

        await controller.RunAsync("Send email", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenApproval);
        Assert.Contains("Gmail", seenApproval!.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentController_TypeTextWithEmbeddedNewlineInSlack_TriggersSendGuardApproval()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_nl1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_nl", "name": "type_text", "input": { "text": "Hello team\n", "press_enter": false } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_nl2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Blocked newline send." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        ApprovalRequest? seenApproval = null;
        var approval = new StubApproval(req =>
        {
            seenApproval = req;
            return new ApprovalDecision(false, "Denied newline");
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { GateMessagingSend = true },
            new FakeCapture(),
            new FakeUia("slack", "#engineering - Slack"),
            new InputService(),
            new RecordingOverlayPresenter(),
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new NoWindowInFront());

        await controller.RunAsync("Message Slack", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenApproval);
        Assert.Contains("Hello team", seenApproval!.RawCommand);
        Assert.Contains("Line breaks", seenApproval.Reason);
    }

    [Fact]
    public async Task AgentController_ClickSendButtonInDiscord_TriggersSendGuardApproval()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_clk1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_clk", "name": "click", "input": { "x": 1220, "y": 815, "label": "Send" } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_clk2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Blocked Send click." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        ApprovalRequest? seenApproval = null;
        var approval = new StubApproval(req =>
        {
            seenApproval = req;
            return new ApprovalDecision(false, "Denied send click");
        });

        using var client = new ClaudeAgentClient(handler);
        var uia = new FakeUia("discord", "#general - Discord",
            [new UiElementInfo { Id = 1, Name = "Send", ControlType = "Button", X = 1200, Y = 800, Width = 60, Height = 30 }]);

        var controller = new AgentController(
            new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 100 },
            new FakeCapture(),
            uia,
            new InputService(),
            new RecordingOverlayPresenter(),
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new NoWindowInFront());

        await controller.RunAsync("Click Send", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenApproval);
        Assert.Contains("Send", seenApproval!.RawCommand, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentController_ClickElementSendButtonInGmail_TriggersSendGuardApproval()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_ce1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_ce", "name": "click_element", "input": { "element_id": 7, "snapshot_id": 1 } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_ce2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Blocked click_element Send." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        ApprovalRequest? seenApproval = null;
        var approval = new StubApproval(req =>
        {
            seenApproval = req;
            return new ApprovalDecision(false, "Denied click_element send");
        });

        using var client = new ClaudeAgentClient(handler);
        var uia = new FakeUia("chrome", "Compose - Gmail - Google Chrome",
            [new UiElementInfo { Id = 7, Name = "Send", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]);

        var controller = new AgentController(
            new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 100 },
            new FakeCapture(),
            uia,
            new InputService(),
            new RecordingOverlayPresenter(),
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new NoWindowInFront());

        await controller.RunAsync("Send email via element", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenApproval);
        Assert.Contains("Send", seenApproval!.RawCommand, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Gmail", seenApproval.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Keeps these tests independent of the machine they run on. Without it the controller reads the real desktop,
    /// and on a build server the window in front is a console, which raises the terminal card before the send card.
    /// </summary>
    private sealed class NoWindowInFront : IWindowProbe
    {
        public WindowProbeInfo GetForeground() => WindowProbeInfo.None;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => WindowProbeInfo.None;
    }

    private sealed class RecordingOverlayPresenter : IOverlayPresenter
    {
        public List<string> HudMessages { get; } = new();
        public List<(string Title, string Message)> Toasts { get; } = new();
        public int HideHudCount { get; private set; }
        public int PersistentAnnotationCount => 0;
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }

        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() { }
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) => HudMessages.Add(actionText);
        public void HideActionHud() => HideHudCount++;
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) => Toasts.Add((title, message));
        public void ShowAnnotation(AnnotationSpec spec) { }
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() { }
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class FakeCapture : IScreenCaptureService
    {
        private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
        public ScreenScaleMap GetCurrentScaleMap() => _map;
        public void ResetDiffBaseline() { }
        public void CommitDiffBaseline(ScreenCaptureFrame frame) { }
        public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true) => CaptureRegion(_map, updateBaseline, true);
        public ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true) =>
            new()
            {
                JpegBytes = encodeJpeg ? [0xFF, 0xD8] : [],
                Base64Jpeg = encodeJpeg ? "/9g=" : "",
                BgraPixels = new byte[16],
                NativeBgraPixels = new byte[16],
                ScaleMap = scaleMap,
                DiffFromPrevious = 1.0
            };
        public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame) => CaptureRegion(frame.ScaleMap, false, true);
        public Task<DriftCheckResult> EvaluatePreClickDriftAsync(ScreenCaptureFrame decisionFrame, int targetPhysicalX, int targetPhysicalY, CancellationToken ct) =>
            Task.FromResult(new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));
        public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null) =>
            new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", PhysicalLeft = 0, PhysicalTop = 0, PhysicalWidth = desiredPhysicalWidth, PhysicalHeight = desiredPhysicalHeight, ModelLeft = 0, ModelTop = 0, ModelRight = 200, ModelBottom = 150 };
        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));
        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
    }

    private sealed class FakeUia : IUiAutomationService
    {
        private readonly string _proc;
        private readonly string _title;
        private readonly List<UiElementInfo> _elements;
        public FakeUia(string proc, string title, List<UiElementInfo>? elements = null)
        {
            _proc = proc;
            _title = title;
            _elements = elements ?? [];
        }
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = _proc, WindowTitle = _title, Elements = _elements });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct)
        {
            var match = _elements.FirstOrDefault(e => e.Id == elementId);
            if (match is null)
            {
                return Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, string.Empty, string.Empty, false, IntPtr.Zero, "Not found"));
            }

            return Task.FromResult(new ResolvedLiveElement(true, false, match.X + match.Width / 2, match.Y + match.Height / 2, new Rect(match.X, match.Y, match.Width, match.Height), match.Name, match.ControlType, false, IntPtr.Zero, string.Empty));
        }
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect clickedLivePhysicalBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(null);
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, string.Empty, string.Empty, Rect.Empty, false));
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }

    private sealed class StubApproval : IApprovalService
    {
        private readonly Func<ApprovalRequest, ApprovalDecision> _fn;
        public StubApproval(Func<ApprovalRequest, ApprovalDecision> fn) => _fn = fn;
        public Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) => Task.FromResult(_fn(request));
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
