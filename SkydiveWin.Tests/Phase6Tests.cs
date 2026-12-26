using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase6Tests
{
    [Theory]
    [InlineData("https://navigator.local/katex/katex.min.js", true)]
    [InlineData("https://navigator.local/katex/katex.min.css", true)]
    [InlineData("https://navigator.local/katex/fonts/KaTeX_Main-Regular.woff2", true)]
    [InlineData("https://navigator.local/nav-chart.js", true)]
    [InlineData("http://navigator.local/nav-chart.js", false)]
    [InlineData("https://navigator.local/../../appsettings.json", false)]
    [InlineData("https://navigator.local/katex/..%5C..%5Cappsettings.json", false)]
    [InlineData("https://navigator.local/katex/%2e%2e%5csecret.txt", false)]
    [InlineData("https://navigator.local/katex/fonts/evil.js", false)]
    [InlineData("https://navigator.local/nav-chart.js?exfil=secret", false)]
    [InlineData("https://navigator.local/other.js", false)]
    [InlineData("https://cdn.jsdelivr.net/npm/katex/dist/katex.min.js", false)]
    public void ArtifactHtmlSandbox_ResourceFilterAllowsOnlyOfflineVendorAssets(string uri, bool expected)
    {
        Assert.Equal(expected, ArtifactHtmlSandbox.IsAllowedResourceUri(uri));
    }

    [Fact]
    public void ArtifactHtmlSandbox_NavigationFilterBlocksNavigatorLocal()
    {
        Assert.False(ArtifactHtmlSandbox.IsAllowedNavigationUri("https://navigator.local/katex/katex.min.js"));
        Assert.False(ArtifactHtmlSandbox.IsAllowedNavigationUri("https://navigator.local/"));
    }

    [Fact]
    public void ArtifactHtmlSandbox_StandaloneExportInlinesKatexFontsAndNavChartOffline()
    {
        string? vendorDir = ArtifactHtmlSandbox.ResolveVendorDirectory();
        Assert.NotNull(vendorDir);
        Assert.True(Directory.Exists(vendorDir));

        string exported = ArtifactHtmlSandbox.BuildStandaloneExportHtml(
            "Hybrid Proof & Chart",
            "<div>$$\\Pr[A] \\le \\epsilon$$</div><div id='c'></div>",
            vendorDir);

        Assert.Contains("Hybrid Proof &amp; Chart", exported);
        Assert.Contains("sandbox=\"allow-scripts\"", exported);
        Assert.DoesNotContain("allow-top-navigation", exported);
        Assert.Contains("data:font/woff2;base64,", exported);
        Assert.Contains("NavChart", exported);
        Assert.Contains("katex", exported, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArtifactHtmlSandbox.StandaloneOuterShellCsp, exported);
        Assert.DoesNotContain("https://navigator.local", exported, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScreenWatcher_PendingVerificationAndDisarmUntilChangePreventDropsAndRebilling()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);
        var state = new ScreenWatcherState
        {
            Id = "w-ai",
            Title = "Build",
            Mode = ScreenWatchMode.Settle,
            TargetWindowHandle = new IntPtr(1),
            WindowTitle = "Terminal",
            ChangeThreshold = 0.015,
            SettleThreshold = 0.002,
            RequiredStableFrames = 2,
            CreatedAtUtc = t0,
            ExpiresAtUtc = t0.AddMinutes(30)
        };

        // Baseline + 2 stable frames -> Triggered
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0));
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(2)));
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(4)));

        // If rate-limited, PendingAiVerification stays true and fires on subsequent poll without dropping trigger!
        state.PendingAiVerification = true;
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(6)));
        state.PendingAiVerification = false;

        // If AI returned triggered=false, DisarmedUntilChange prevents re-verifying identical unchanged frames!
        state.DisarmedUntilChange = true;
        state.ConsecutiveStableFrames = 0;
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(70)));
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(140)));

        // Once screen actually changes, watcher re-arms and settles again cleanly.
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.05, t0.AddSeconds(150)));
        Assert.False(state.DisarmedUntilChange);
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(152)));
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(state, 0.0, t0.AddSeconds(154)));
    }

    [Fact]
    public void ScreenWatcher_UniformColorBufferDetectedAsCaptureFailure()
    {
        byte[] solidBlack = new byte[40 * 30 * 4];
        byte[] nonUniform = new byte[40 * 30 * 4];
        nonUniform[200] = 200;

        Assert.True(ScreenWatcherService.IsUniformColorBuffer(solidBlack, 40, 30));
        Assert.False(ScreenWatcherService.IsUniformColorBuffer(nonUniform, 40, 30));
    }

    [Fact]
    public void ScreenWatcher_CaretFilteredDiffIgnoresBlinkingCaretButDetectsRealChange()
    {
        const int w = 100;
        const int h = 60;
        byte[] frameA = new byte[w * h * 4];
        byte[] frameCaret = new byte[w * h * 4];
        byte[] frameBanner = new byte[w * h * 4];

        // Draw a 2x18px blinking terminal caret in frameCaret
        for (int y = 10; y < 28; y++)
        {
            for (int x = 20; x < 22; x++)
            {
                int idx = (y * w + x) * 4;
                frameCaret[idx] = 255;
                frameCaret[idx + 1] = 255;
                frameCaret[idx + 2] = 255;
            }
        }

        // Draw a 40x12px status badge change ("Build succeeded") in frameBanner
        for (int y = 20; y < 32; y++)
        {
            for (int x = 10; x < 50; x++)
            {
                int idx = (y * w + x) * 4;
                frameBanner[idx] = 50;
                frameBanner[idx + 1] = 220;
                frameBanner[idx + 2] = 100;
            }
        }

        double caretDiff = ScreenWatcherService.ComputeCaretFilteredRegionDiff(frameA, frameCaret, w, h);
        double bannerDiff = ScreenWatcherService.ComputeCaretFilteredRegionDiff(frameA, frameBanner, w, h);

        Assert.Equal(0.0, caretDiff);
        Assert.True(bannerDiff >= 0.05);
    }

    [Fact]
    public void ScreenWatcher_EvaluatePollFrameHandlesChangeSettleAndExpiry()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);

        // Change mode
        var changeState = new ScreenWatcherState
        {
            Id = "w1",
            Title = "Status",
            Mode = ScreenWatchMode.Change,
            TargetWindowHandle = new IntPtr(1),
            WindowTitle = "App",
            ChangeThreshold = 0.015,
            CreatedAtUtc = t0,
            ExpiresAtUtc = t0.AddMinutes(30)
        };
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(changeState, 0.0, t0)); // baseline
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(changeState, 0.005, t0.AddSeconds(2)));
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(changeState, 0.04, t0.AddSeconds(4)));

        // Settle mode (requires 3 consecutive stable frames)
        var settleState = new ScreenWatcherState
        {
            Id = "w2",
            Title = "Build",
            Mode = ScreenWatchMode.Settle,
            TargetWindowHandle = new IntPtr(1),
            WindowTitle = "Terminal",
            SettleThreshold = 0.002,
            RequiredStableFrames = 3,
            CreatedAtUtc = t0,
            ExpiresAtUtc = t0.AddMinutes(30)
        };
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.0, t0)); // baseline
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.08, t0.AddSeconds(2))); // scrolling
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.001, t0.AddSeconds(4))); // stable #1
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.001, t0.AddSeconds(6))); // stable #2
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.05, t0.AddSeconds(8))); // blip resets counter
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.0, t0.AddSeconds(10))); // stable #1
        Assert.Equal(WatcherPollOutcome.Continue, ScreenWatcherService.EvaluatePollFrame(settleState, 0.0, t0.AddSeconds(12))); // stable #2
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(settleState, 0.0, t0.AddSeconds(14))); // stable #3 -> fire!

        // Expiry
        Assert.Equal(WatcherPollOutcome.Expired, ScreenWatcherService.EvaluatePollFrame(settleState, 0.0, t0.AddMinutes(31)));
    }

    [Fact]
    public void ScreenWatcher_AiRateLimiterCapsChecksAtOncePerMinute()
    {
        using var svc = new ScreenWatcherService(new AppSettings());
        var t0 = new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);

        Assert.True(svc.TryAcquireAiCheckSlot(t0));
        Assert.False(svc.TryAcquireAiCheckSlot(t0.AddSeconds(10)));
        Assert.False(svc.TryAcquireAiCheckSlot(t0.AddSeconds(59)));
        Assert.True(svc.TryAcquireAiCheckSlot(t0.AddSeconds(60)));
    }

    [Fact]
    public async Task ClaudeAgentClient_SendToollessWatcherCheckSendsZeroToolsAndParsesJson()
    {
        JsonObject? sentPayload = null;
        var handler = new Phase6StubHandler(body =>
        {
            sentPayload = JsonNode.Parse(body)!.AsObject();
            return """
            {
              "id": "msg_watch_1",
              "type": "message",
              "role": "assistant",
              "stop_reason": "end_turn",
              "content": [
                { "type": "text", "text": "{\"triggered\": true, \"summary\": \"Build succeeded with 0 errors.\"}" }
              ],
              "usage": { "input_tokens": 310, "output_tokens": 18 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var res = await client.SendToollessWatcherCheckAsync(
            "sk-ant-test",
            "claude-haiku-5-5",
            "/9g=",
            "Dotnet Build",
            "Build finished",
            CancellationToken.None);

        Assert.NotNull(sentPayload);
        Assert.Null(sentPayload!["tools"]);
        Assert.Equal(256, sentPayload["max_tokens"]?.GetValue<int>());
        Assert.True(res.Triggered);
        Assert.Equal("Build succeeded with 0 errors.", res.Summary);
        Assert.Equal(310, res.InputTokens);
        Assert.Equal(18, res.OutputTokens);
    }

    [Fact]
    public async Task AgentController_WatchScreenAndStopWatchersExecuteCleanly()
    {
        int calls = 0;
        var handler = new Phase6StubHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return """
                {
                  "id": "m1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    {
                      "type": "tool_use",
                      "id": "t_w1",
                      "name": "watch_screen",
                      "input": { "title": "Cargo Build", "mode": "settle", "condition": "Build completed", "max_minutes": 45 }
                    }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 45 }
                }
                """;
            }

            if (calls == 2)
            {
                return """
                {
                  "id": "m2",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_w2", "name": "stop_watchers", "input": {} }
                  ],
                  "usage": { "input_tokens": 520, "output_tokens": 25 }
                }
                """;
            }

            return """
            {
              "id": "m3",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Watcher tested." } }
              ],
              "usage": { "input_tokens": 540, "output_tokens": 20 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var watcherSpy = new FakeScreenWatcher();
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new Phase6FakeCapture(),
            new Phase6FakeUia(),
            new InputService(),
            new Phase6FakeOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            screenWatcher: watcherSpy);

        await controller.RunAsync("Watch this build", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Single(watcherSpy.Started);
        Assert.Equal("Cargo Build", watcherSpy.Started[0].Title);
        Assert.Equal(ScreenWatchMode.Settle, watcherSpy.Started[0].Mode);
        Assert.Equal(1, watcherSpy.StopCalls);

        // Verify watcher usage attribution updates total cost WITHOUT mutating TurnCount or speed telemetry or HUD state!
        int turnsBefore = controller.SessionUsage.TurnCount;
        long lastDurBefore = controller.SessionUsage.LastTurnDurationMs;
        double before = controller.SessionUsage.EstimatedCostUsd;
        bool stateChangedFired = false;
        bool usageChangedFired = false;
        controller.StateChanged += (_, _, _) => stateChangedFired = true;
        controller.UsageChanged += _ => usageChangedFired = true;

        controller.RecordExternalUsage(300, 20, 0.00004);

        Assert.True(controller.SessionUsage.EstimatedCostUsd > before);
        Assert.Equal(turnsBefore, controller.SessionUsage.TurnCount);
        Assert.Equal(lastDurBefore, controller.SessionUsage.LastTurnDurationMs);
        Assert.False(stateChangedFired);
        Assert.True(usageChangedFired);
    }

    private sealed class FakeScreenWatcher : IScreenWatcherService
    {
        public int ActiveWatcherCount { get; private set; }
        public List<ScreenWatcherRequest> Started { get; } = new();
        public int StopCalls { get; private set; }
        public event Action<int>? ActiveWatcherCountChanged { add { } remove { } }
        public event Action<ScreenWatcherTriggerEvent>? WatcherTriggered { add { } remove { } }
        public event Action<long, long, double>? WatcherUsageIncurred { add { } remove { } }

        public ScreenWatcherSummary StartWatcher(ScreenWatcherRequest request)
        {
            Started.Add(request);
            ActiveWatcherCount++;
            return new ScreenWatcherSummary("watch-test", request.Title, request.Mode, "Terminal", request.Condition, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(request.MaxDurationMinutes));
        }

        public int StopWatchers(string? id = null)
        {
            StopCalls++;
            int c = ActiveWatcherCount;
            ActiveWatcherCount = 0;
            return c;
        }

        public IReadOnlyList<ScreenWatcherSummary> ListWatchers() => Array.Empty<ScreenWatcherSummary>();
    }

    private sealed class Phase6StubHandler(Func<string, string> fn) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fn(body), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Phase6FakeOverlay : IOverlayPresenter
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

    private sealed class Phase6FakeCapture : IScreenCaptureService
    {
        private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
        public ScreenScaleMap GetCurrentScaleMap() => _map;
        public void ResetDiffBaseline() { }
        public void CommitDiffBaseline(ScreenCaptureFrame frame) { }
        public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true) => CaptureRegion(_map, updateBaseline, true);
        public ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true) =>
            new() { JpegBytes = encodeJpeg ? [0xFF, 0xD8] : [], Base64Jpeg = encodeJpeg ? "/9g=" : "", BgraPixels = new byte[16], NativeBgraPixels = new byte[16], ScaleMap = scaleMap, DiffFromPrevious = 1.0 };
        public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame) =>
            new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", BgraPixels = frame.BgraPixels, NativeBgraPixels = frame.NativeBgraPixels, ScaleMap = frame.ScaleMap, DiffFromPrevious = frame.DiffFromPrevious };
        public Task<DriftCheckResult> EvaluatePreClickDriftAsync(ScreenCaptureFrame decisionFrame, int targetPhysicalX, int targetPhysicalY, CancellationToken ct) =>
            Task.FromResult(new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));
        public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null) =>
            new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", PhysicalLeft = 0, PhysicalTop = 0, PhysicalWidth = desiredPhysicalWidth, PhysicalHeight = desiredPhysicalHeight, ModelLeft = 0, ModelTop = 0, ModelRight = 200, ModelBottom = 150 };
        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));
        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
    }

    private sealed class Phase6FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "wt", WindowTitle = "PowerShell", TargetWindowHandle = new IntPtr(0x100), Elements = [] });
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
