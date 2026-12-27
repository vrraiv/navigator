using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase5Tests
{
    [Fact]
    public async Task ParseSseStream_ReassemblesThinkingRedactedTextAndToolUseWithProgress()
    {
        string sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_sse_1","usage":{"input_tokens":1200,"cache_creation_input_tokens":400,"cache_read_input_tokens":800,"output_tokens":1}}}

            event: ping
            data: {"type":"ping"}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Step 1: "}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"plan widget."}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig_abc123"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"opaque_blob_xyz"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":1}

            event: content_block_start
            data: {"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"Opening view."}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":2}

            event: content_block_start
            data: {"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_1","name":"render_artifact","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"id\":\"viz\","}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"\"title\":\"Chart\",\"html\":\"<div>ok</div>\"}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":3}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":85}}

            event: message_stop
            data: {"type":"message_stop"}

            """;

        var progressEvents = new List<ClaudeStreamProgress>();
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));

        var res = await ClaudeAgentClient.ParseSseStreamAsync(
            ms,
            progressEvents.Add,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        Assert.Equal("tool_use", res.StopReason);
        Assert.Equal(1200, res.InputTokens);
        Assert.Equal(400, res.CacheCreationInputTokens);
        Assert.Equal(800, res.CacheReadInputTokens);
        Assert.Equal(85, res.OutputTokens);
        Assert.Single(res.TextBlocks);
        Assert.Equal("Opening view.", res.TextBlocks[0]);
        Assert.Single(res.ToolCalls);
        Assert.Equal("render_artifact", res.ToolCalls[0].Name);
        Assert.Equal("viz", res.ToolCalls[0].Input["id"]?.GetValue<string>());
        Assert.Equal("Chart", res.ToolCalls[0].Input["title"]?.GetValue<string>());

        Assert.Equal(4, res.RawAssistantContent.Count);
        Assert.Equal("thinking", res.RawAssistantContent[0]?["type"]?.GetValue<string>());
        Assert.Equal("Step 1: plan widget.", res.RawAssistantContent[0]?["thinking"]?.GetValue<string>());
        Assert.Equal("sig_abc123", res.RawAssistantContent[0]?["signature"]?.GetValue<string>());
        Assert.Equal("redacted_thinking", res.RawAssistantContent[1]?["type"]?.GetValue<string>());
        Assert.Equal("opaque_blob_xyz", res.RawAssistantContent[1]?["data"]?.GetValue<string>());

        Assert.Contains(progressEvents, p => p.Kind == ClaudeStreamProgressKind.ToolStart && p.ToolName == "render_artifact");
        Assert.True(res.TimeToFirstTokenMs >= 1);
        Assert.True(res.GenerationDurationMs >= 1);
    }

    [Fact]
    public async Task ParseSseStream_ThrowsOnMidStreamErrorEvent()
    {
        string sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_err","usage":{"input_tokens":100,"output_tokens":0}}}

            event: error
            data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}

            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            ClaudeAgentClient.ParseSseStreamAsync(ms, null, TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Contains("overloaded_error", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("temporarily unavailable", UserFacingFormatter.FormatError(ex), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ParseSseStream_EnforcesPerEventIdleTimeout()
    {
        using var stalled = new StalledReadStream();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            ClaudeAgentClient.ParseSseStreamAsync(stalled, null, TimeSpan.FromMilliseconds(120), CancellationToken.None));
    }

    [Fact]
    public async Task ParseSseStream_ThrowsIOExceptionOnTruncatedEofBeforeMessageStop()
    {
        string truncatedSse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_eof","usage":{"input_tokens":100,"output_tokens":0}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"half thought"}}

            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(truncatedSse));
        await Assert.ThrowsAsync<IOException>(() =>
            ClaudeAgentClient.ParseSseStreamAsync(ms, null, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task ParseSseStream_DropsUnsignedThinkingAndTruncatedToolJsonOnMaxTokens()
    {
        string sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_trunc","usage":{"input_tokens":100,"output_tokens":1}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"no signature here"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_trunc","name":"render_artifact","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"title\":\"Cut off"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":1}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":12288}}

            event: message_stop
            data: {"type":"message_stop"}

            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var res = await ClaudeAgentClient.ParseSseStreamAsync(ms, null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("max_tokens", res.StopReason);
        Assert.Empty(res.ToolCalls);
        Assert.DoesNotContain(res.RawAssistantContent, b => b?["type"]?.GetValue<string>() == "thinking");
    }

    [Fact]
    public async Task SendTurnAsync_RetriesOnceOnMidStreamOverloadedBeforeContent()
    {
        int calls = 0;
        var handler = new Phase5StubHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return CreateSseResponse("""
                    event: message_start
                    data: {"type":"message_start","message":{"id":"msg_ov","usage":{"input_tokens":100,"output_tokens":0}}}

                    event: error
                    data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}

                    """);
            }

            return CreateSseResponse(BuildSseToolUse("toolu_ok", "done", "{\"summary\":\"Recovered.\"}"));
        });

        using var client = new ClaudeAgentClient(handler);
        var history = new List<JsonObject>
        {
            new()
            {
                ["role"] = "user",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "hi" } }
            }
        };

        var res = await client.SendTurnAsync("sk-ant-test", "claude-haiku-5-5", history, 1408, 792, "medium", CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Single(res.ToolCalls);
        Assert.Equal("done", res.ToolCalls[0].Name);
    }

    [Fact]
    public void CursorPointContext_ExpiresAfterMaxAge()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var ctx = new CursorPointContext(100, 200, new IntPtr(1), "Notes", "chrome", null, t0);

        Assert.False(ctx.IsExpired(t0.AddSeconds(30), TimeSpan.FromSeconds(90)));
        Assert.True(ctx.IsExpired(t0.AddSeconds(120), TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public async Task AgentController_FollowUpThreadEmbedsScreenshotInsideDoneToolResult()
    {
        var capturedPayloads = new List<JsonObject>();
        int callNum = 0;

        var handler = new Phase5StubHandler((reqBody, _) =>
        {
            callNum++;
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());

            string sse = callNum == 1
                ? BuildSseToolUse("toolu_done_1", "done", "{\"summary\":\"Created chart.\"}")
                : BuildSseToolUse("toolu_done_2", "done", "{\"summary\":\"Added K slider.\"}");

            return CreateSseResponse(sse);
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = CreateController(client);

        await controller.RunAsync("Plot a curve", dryRun: false, IntPtr.Zero, CancellationToken.None);
        Assert.True(controller.HasActiveThread);

        await controller.RunAsync("Add a K slider to that chart", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, capturedPayloads.Count);
        Assert.True(capturedPayloads[0]["stream"]?.GetValue<bool>());

        // Follow-up request must preserve prior user + assistant(done) + new user containing tool_result(toolu_done_1) with embedded image!
        var followUpMsgs = capturedPayloads[1]["messages"]!.AsArray();
        Assert.Equal(3, followUpMsgs.Count);
        Assert.Equal("user", followUpMsgs[0]?["role"]?.GetValue<string>());
        Assert.Equal("assistant", followUpMsgs[1]?["role"]?.GetValue<string>());
        Assert.Equal("user", followUpMsgs[2]?["role"]?.GetValue<string>());

        var user2Content = followUpMsgs[2]!["content"]!.AsArray();
        var doneResult = user2Content[0]!.AsObject();
        Assert.Equal("tool_result", doneResult["type"]?.GetValue<string>());
        Assert.Equal("toolu_done_1", doneResult["tool_use_id"]?.GetValue<string>());

        // Screenshot lives inside the done tool_result so clear_tool_uses_20250919 clears it on later turns,
        // while the follow-up user instruction ALSO sits in a sibling text block so context clearing never erases it!
        var trContent = doneResult["content"]!.AsArray();
        Assert.Contains(trContent, b => b?["type"]?.GetValue<string>() == "image");
        Assert.True(user2Content.Count >= 2);
        Assert.Equal("text", user2Content[1]?["type"]?.GetValue<string>());
        Assert.Contains("Add a K slider", user2Content[1]?["text"]?.GetValue<string>() ?? string.Empty);
    }

    [Fact]
    public async Task AgentController_MidStreamCancelRollsBackDanglingUserTurnForCleanRetry()
    {
        var capturedPayloads = new List<JsonObject>();
        int callNum = 0;

        var handler = new Phase5StubHandler(async (reqBody, ct) =>
        {
            callNum++;
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());

            if (callNum == 1)
            {
                return CreateSseResponse(BuildSseToolUse("toolu_done_1", "done", "{\"summary\":\"Step 1 done.\"}"));
            }

            if (callNum == 2)
            {
                await Task.Delay(5000, ct);
                return CreateSseResponse(BuildSseToolUse("toolu_never", "done", "{}"));
            }

            return CreateSseResponse(BuildSseToolUse("toolu_done_3", "done", "{\"summary\":\"Recovered cleanly.\"}"));
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = CreateController(client);

        await controller.RunAsync("First step", dryRun: false, IntPtr.Zero, CancellationToken.None);

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(90));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            controller.RunAsync("Second step that gets cancelled mid-stream", dryRun: false, IntPtr.Zero, cancelCts.Token));

        // Retry after mid-stream cancel must have clean 3-message history (user1 -> assistant1 -> user_retry with toolu_done_1), NOT two user messages!
        await controller.RunAsync("Try again", dryRun: false, IntPtr.Zero, CancellationToken.None);

        var retryMsgs = capturedPayloads[2]["messages"]!.AsArray();
        Assert.Equal(3, retryMsgs.Count);
        Assert.Equal("user", retryMsgs[0]?["role"]?.GetValue<string>());
        Assert.Equal("assistant", retryMsgs[1]?["role"]?.GetValue<string>());
        Assert.Equal("user", retryMsgs[2]?["role"]?.GetValue<string>());
        Assert.Equal("toolu_done_1", retryMsgs[2]!["content"]![0]!["tool_use_id"]?.GetValue<string>());
    }

    [Fact]
    public async Task AgentController_MidToolCancelRecordsErrorToolResultAndRecoversOnFollowUp()
    {
        var capturedPayloads = new List<JsonObject>();
        int callNum = 0;

        var handler = new Phase5StubHandler((reqBody, _) =>
        {
            callNum++;
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());

            if (callNum == 1)
            {
                return CreateSseResponse(BuildSseToolUse("toolu_wait_1", "wait", "{\"duration_ms\":4000,\"reason\":\"pause\"}"));
            }

            return CreateSseResponse(BuildSseToolUse("toolu_done_2", "done", "{\"summary\":\"Retried after cancel.\"}"));
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = CreateController(client);

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(180));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            controller.RunAsync("Wait briefly", dryRun: false, IntPtr.Zero, cancelCts.Token));

        // Follow-up must carry is_error=true tool_result for toolu_wait_1 AND place screenshot as sibling block (never inside is_error tool_result!)
        await controller.RunAsync("Try again", dryRun: false, IntPtr.Zero, CancellationToken.None);

        var retryMsgs = capturedPayloads[1]["messages"]!.AsArray();
        Assert.Equal(3, retryMsgs.Count);
        var user2Content = retryMsgs[2]!["content"]!.AsArray();
        var errResult = user2Content[0]!.AsObject();
        Assert.Equal("tool_result", errResult["type"]?.GetValue<string>());
        Assert.Equal("toolu_wait_1", errResult["tool_use_id"]?.GetValue<string>());
        Assert.True(errResult["is_error"]?.GetValue<bool>());
        Assert.Contains("Cancelled by user", errResult["content"]!.ToJsonString());
        Assert.Equal("image", user2Content[1]?["type"]?.GetValue<string>());
    }

    [Fact]
    public async Task AgentController_PointAndAskAlwaysAttaches480x320CursorCrop()
    {
        var capturedPayloads = new List<JsonObject>();
        var captureSpy = new Phase5FakeCapture();

        var handler = new Phase5StubHandler((reqBody, _) =>
        {
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());
            return CreateSseResponse(BuildSseToolUse("toolu_done", "done", "{\"summary\":\"Explained formula.\"}"));
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = CreateController(client, captureSpy);

        var cursorCtx = new CursorPointContext(
            PhysicalX: 960,
            PhysicalY: 540,
            RootWindowHandle: new IntPtr(0x1234),
            WindowTitle: "Lecture Notes.pdf",
            ProcessName: "chrome",
            HitTest: new PointHitTestSummary(true, 1, "Text", "Equation (4)", new Rect(900, 520, 120, 30), false));

        // Note: prompt intentionally has NO deictic keywords like "this" or "here" — crop must still attach!
        await controller.RunAsync("Explain the notation", dryRun: false, IntPtr.Zero, CancellationToken.None, cursorContext: cursorCtx);

        Assert.Equal(1, captureSpy.ZoomCropCalls);
        Assert.Equal(480, captureSpy.LastZoomWidth);
        Assert.Equal(320, captureSpy.LastZoomHeight);

        var userContent = capturedPayloads[0]["messages"]![0]!["content"]!.AsArray();
        // Full screenshot + 480x320 cursor crop + context text
        Assert.Equal(2, userContent.Count(b => b?["type"]?.GetValue<string>() == "image"));
        // The user's request is the last block; Navigator's status and the screen content come just before it.
        Assert.StartsWith(TrustBoundary.UserRequestMarker, userContent[^1]!["text"]!.GetValue<string>());
        string promptText = userContent[^2]!["text"]!.GetValue<string>();
        Assert.Contains("Point & Ask cursor context", promptText);
        Assert.Contains("Equation (4)", promptText);
    }

    [Fact]
    public async Task AgentController_ResetThreadAndDryRunToggleStartFreshHistory()
    {
        var capturedPayloads = new List<JsonObject>();
        var handler = new Phase5StubHandler((reqBody, _) =>
        {
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());
            return CreateSseResponse(BuildSseToolUse("toolu_d", "done", "{\"summary\":\"Ok.\"}"));
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = CreateController(client);

        await controller.RunAsync("Task A", dryRun: false, IntPtr.Zero, CancellationToken.None);
        Assert.True(controller.HasActiveThread);

        // Switching to Preview Only auto-resets thread
        await controller.RunAsync("Task B", dryRun: true, IntPtr.Zero, CancellationToken.None);
        Assert.Single(capturedPayloads[1]["messages"]!.AsArray());

        // Explicit ResetThread clears active thread
        controller.ResetThread("test");
        Assert.False(controller.HasActiveThread);
    }

    private static AgentController CreateController(ClaudeAgentClient client, Phase5FakeCapture? capture = null) =>
        new(
            new AppSettings { Model = "claude-haiku-5-5" },
            capture ?? new Phase5FakeCapture(),
            new Phase5FakeUia(),
            new InputService(),
            new Phase5FakeOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test");

    private static string BuildSseToolUse(string id, string name, string inputJson)
    {
        string escaped = System.Text.Json.JsonSerializer.Serialize(inputJson);
        return string.Join("\n",
            "event: message_start",
            "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"usage\":{\"input_tokens\":500,\"output_tokens\":1}}}",
            "",
            "event: content_block_start",
            $"data: {{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{{\"type\":\"tool_use\",\"id\":\"{id}\",\"name\":\"{name}\",\"input\":{{}}}}}}",
            "",
            "event: content_block_delta",
            $"data: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{escaped}}}}}",
            "",
            "event: content_block_stop",
            "data: {\"type\":\"content_block_stop\",\"index\":0}",
            "",
            "event: message_delta",
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":25}}",
            "",
            "event: message_stop",
            "data: {\"type\":\"message_stop\"}",
            "",
            "");
    }

    private static HttpResponseMessage CreateSseResponse(string sseText)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseText, Encoding.UTF8)
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private sealed class Phase5StubHandler : HttpMessageHandler
    {
        private readonly Func<string, CancellationToken, Task<HttpResponseMessage>> _fn;
        public Phase5StubHandler(Func<string, CancellationToken, HttpResponseMessage> fn)
            => _fn = (body, ct) => Task.FromResult(fn(body, ct));
        public Phase5StubHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> fn)
            => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return await _fn(body, cancellationToken);
        }
    }

    private sealed class StalledReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Phase5FakeOverlay : IOverlayPresenter
    {
        public int PersistentAnnotationCount => 0;
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }
        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() { }
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
        public void ShowAnnotation(AnnotationSpec spec) { }
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() { }
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class Phase5FakeCapture : IScreenCaptureService
    {
        private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
        public int ZoomCropCalls { get; private set; }
        public int LastZoomWidth { get; private set; }
        public int LastZoomHeight { get; private set; }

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
        public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null)
        {
            ZoomCropCalls++;
            LastZoomWidth = desiredPhysicalWidth;
            LastZoomHeight = desiredPhysicalHeight;
            return new()
            {
                JpegBytes = [0xFF, 0xD8],
                Base64Jpeg = "/9g=",
                PhysicalLeft = 720,
                PhysicalTop = 380,
                PhysicalWidth = desiredPhysicalWidth,
                PhysicalHeight = desiredPhysicalHeight,
                ModelLeft = 528,
                ModelTop = 278,
                ModelRight = 880,
                ModelBottom = 513
            };
        }
        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));
        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
    }

    private sealed class Phase5FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "chrome", WindowTitle = "Lecture Notes.pdf", Elements = [] });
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
}
