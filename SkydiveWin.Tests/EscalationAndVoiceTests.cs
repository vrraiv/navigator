using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class EscalationAndVoiceTests
{
    [Theory]
    [InlineData(true, 10240, 16, VoiceService.ModelLargeV3Turbo)]     // 10 GB RTX 3080
    [InlineData(true, 6144, 16, VoiceService.ModelLargeV3Turbo)]      // 6 GB RTX 3060 Laptop -> full turbo!
    [InlineData(true, 4096, 12, VoiceService.ModelLargeV3Turbo)]      // 4 GB GPU -> full turbo (~2.3 GB peak)
    [InlineData(true, 3072, 12, VoiceService.ModelLargeV3TurboQ5)]    // 3 GB GPU -> q5_0
    [InlineData(true, 1536, 12, VoiceService.ModelSmallEn)]           // < 2.2 GB GPU -> small.en
    [InlineData(false, 6144, 16, VoiceService.ModelSmallEn)]          // CPU 16 threads -> small.en
    [InlineData(false, 0, 4, VoiceService.ModelBaseEn)]               // CPU 4 threads -> base.en
    public void VoiceService_SelectRecommendedModelUses4GbThresholdForFullTurbo(
        bool useGpu,
        long vramMb,
        int cores,
        string expectedModel)
    {
        Assert.Equal(expectedModel, VoiceService.SelectRecommendedModel(useGpu, vramMb, cores));
    }

    [Fact]
    public void VoiceService_RuntimeOrderPrefersCudaThenVulkanBeforeCpu()
    {
        // RTX 3080 with CUDA 13 + CUDA 12 + Vulkan
        var fullOrder = VoiceService.BuildRuntimeLibraryOrder(hasCuda13: true, hasCuda12: true, hasVulkan: true, gpuVramMb: 10240);
        Assert.Equal([RuntimeLibrary.Cuda, RuntimeLibrary.Cuda12, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx], fullOrder);

        // RTX 3060 laptop without CUDA Toolkit installed, but Vulkan driver present -> Vulkan GPU!
        var vulkanOrder = VoiceService.BuildRuntimeLibraryOrder(hasCuda13: false, hasCuda12: false, hasVulkan: true, gpuVramMb: 6144);
        Assert.Equal([RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx], vulkanOrder);

        // CPU-only machine
        var cpuOrder = VoiceService.BuildRuntimeLibraryOrder(hasCuda13: false, hasCuda12: false, hasVulkan: false, gpuVramMb: 0);
        Assert.Equal([RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx], cpuOrder);
    }

    [Theory]
    [InlineData("AMD Radeon(TM) Graphics|NVIDIA GeForce RTX 3060 Laptop GPU", "NVIDIA GeForce RTX 3060 Laptop GPU", 1)] // hybrid laptop
    [InlineData("NVIDIA GeForce RTX 3080", "NVIDIA GeForce RTX 3080", 0)]                                             // discrete only
    [InlineData("AMD Radeon(TM) Graphics", "AMD Radeon Graphics", 0)]                                                 // integrated only
    [InlineData("AMD Radeon(TM) Graphics|AMD Radeon RX 6800M", "AMD Radeon RX 6800M", 1)]                             // same vendor
    [InlineData("NVIDIA GeForce RTX 3080|NVIDIA GeForce RTX 3080 Ti", "NVIDIA GeForce RTX 3080 Ti", 1)]               // exact beats partial
    [InlineData("Intel(R) UHD Graphics|NVIDIA GeForce RTX 3060", "NVIDIA GeForce RTX 3060 Laptop GPU", 1)]            // partial name
    [InlineData("Intel(R) UHD Graphics|NVIDIA RTX A2000", "NVIDIA GPU", 1)]                                           // only NVIDIA device
    [InlineData("Intel(R) UHD Graphics|AMD Radeon RX 6800M", "NVIDIA GeForce RTX 3060", 0)]                           // no match
    [InlineData("AMD Radeon(TM) Graphics|NVIDIA GeForce RTX 3060", null, 0)]                                          // nothing detected
    [InlineData("", "NVIDIA GeForce RTX 3080", 0)]                                                                    // backend not queryable
    public void VulkanDeviceSelector_PicksTheDetectedGpu(string devices, string? gpuName, int expected)
    {
        string[] names = devices.Split('|', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, VulkanDeviceSelector.SelectIndex(names, gpuName));
    }

    [Fact]
    public void VulkanDeviceSelector_KeepsDeviceZeroWhenCudaIsPreferred()
    {
        var order = VoiceService.BuildRuntimeLibraryOrder(hasCuda13: true, hasCuda12: false, hasVulkan: true, gpuVramMb: 6144);
        Assert.Equal((0, null), VulkanDeviceSelector.Resolve(order, "NVIDIA GeForce RTX 3060 Laptop GPU"));
    }

    [Fact]
    public void VulkanDeviceSelector_ReturnsNoDevicesWhenTheBackendIsMissing()
    {
        Assert.Empty(VulkanDeviceSelector.ListDevices(@"C:\does-not-exist\ggml-vulkan-whisper.dll"));
    }

    [Fact]
    public void ModelEscalationTracker_TriggersOnceAtThresholdAndResetsOnProgress()
    {
        var tracker = new ModelEscalationTracker("claude-haiku-5-5");

        tracker.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, "err 1");
        tracker.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, "err 2");
        Assert.False(tracker.ShouldOfferEscalation(enabled: true, "claude-sonnet-4-6", failureThreshold: 3));

        // Progress resets stall count
        tracker.RecordTurnOutcome(hadErrorOrTruncation: false, hadMeaningfulProgress: true);
        Assert.Equal(0, tracker.ConsecutiveStallTurns);

        tracker.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, "err A");
        tracker.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, "err B");
        tracker.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, "err C");
        Assert.True(tracker.ShouldOfferEscalation(enabled: true, "claude-sonnet-4-6", failureThreshold: 3));
        Assert.False(tracker.ShouldOfferEscalation(enabled: false, "claude-sonnet-4-6", failureThreshold: 3));
        Assert.False(tracker.ShouldOfferEscalation(enabled: true, "claude-haiku-5-5", failureThreshold: 3));

        string handoff = tracker.BuildHandoffNote("Fill out form", "claude-haiku-5-5");
        Assert.Contains("Claude Haiku", handoff);
        Assert.Contains("Fill out form", handoff);
        Assert.Contains("err C", handoff);

        tracker.SwitchModel("claude-sonnet-4-6");
        Assert.Equal("claude-sonnet-4-6", tracker.ActiveModel);
        Assert.False(tracker.ShouldOfferEscalation(enabled: true, "claude-sonnet-4-6", failureThreshold: 3));
    }

    [Fact]
    public async Task AgentController_EscalatesWithApprovalClearsPriorThinkingAndBillsAtEscalatedTier()
    {
        var capturedModels = new List<string>();
        var capturedPayloads = new List<JsonObject>();
        int call = 0;

        var handler = new StubHandler(body =>
        {
            call++;
            var json = JsonNode.Parse(body)!.AsObject();
            capturedModels.Add(json["model"]!.GetValue<string>());
            capturedPayloads.Add(json);

            if (call <= 2)
            {
                // Return signed Haiku thinking block + failing tool call (delete_routine nonexistent -> is_error=true)
                return $$"""
                {
                  "id": "m_{{call}}",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "thinking", "thinking": "haiku thought", "signature": "sig_haiku_{{call}}" },
                    { "type": "tool_use", "id": "t_fail_{{call}}", "name": "delete_routine", "input": { "name_or_id": "missing" } }
                  ],
                  "usage": { "input_tokens": 1000, "output_tokens": 100 }
                }
                """;
            }

            return """
            {
              "id": "m_3",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Solved after escalation." } }
              ],
              "usage": { "input_tokens": 1000, "output_tokens": 100 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var approvalSpy = new FakeApprovalService(approve: true);
        var settings = new AppSettings
        {
            Model = "claude-haiku-5-5",
            EnableModelEscalation = true,
            EscalationModel = "claude-sonnet-4-6",
            EscalationFailureThreshold = 2,
            AskBeforeEscalating = true
        };

        var controller = new AgentController(
            settings,
            new FakeCapture(),
            new FakeUia(),
            new InputService(),
            new FakeOverlay(),
            client,
            approvalService: approvalSpy,
            apiKeyProvider: () => "sk-ant-test",
            routineService: new RoutineService(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"esc-test-{Guid.NewGuid():N}.json")));

        await controller.RunAsync("Complete tricky task", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Single(approvalSpy.Requests);
        Assert.Contains("Claude Sonnet", approvalSpy.Requests[0].Title);
        Assert.Equal(["claude-haiku-5-5", "claude-haiku-5-5", "claude-sonnet-4-6"], capturedModels);

        // Turn 3 (Sonnet) MUST start with a fresh 1-message handoff (ZERO Haiku-signed thinking blocks replayed!)
        var sonnetMsgs = capturedPayloads[2]["messages"]!.AsArray();
        Assert.Single(sonnetMsgs);
        Assert.DoesNotContain("sig_haiku_", capturedPayloads[2].ToJsonString());
        Assert.Contains("Escalation handoff", sonnetMsgs[0]!.ToJsonString());

        // Navigator's hand-off line stays above the screen-content header; what earlier tools reported goes under it.
        string handoffBlock = sonnetMsgs[0]!["content"]!.AsArray()
            .Where(b => b?["type"]?.GetValue<string>() == "text")
            .Select(b => b!["text"]!.GetValue<string>())
            .Single(t => t.Contains(TrustBoundary.ScreenContentHeader));
        int headerAt = handoffBlock.IndexOf(TrustBoundary.ScreenContentHeader, StringComparison.Ordinal);
        Assert.True(handoffBlock.IndexOf("Escalation handoff", StringComparison.Ordinal) < headerAt);
        Assert.True(handoffBlock.IndexOf("Blockers reported", StringComparison.Ordinal) > headerAt);

        // Verify Sonnet turn was billed at Sonnet rate ($3/M in + $15/M out = $0.0045), much higher than Haiku ($0.00015)
        Assert.True(controller.SessionUsage.EstimatedCostUsd > 0.004);
    }

    [Fact]
    public async Task AgentController_DeniedEscalationStaysOnPrimaryModelWithoutNaggingAgain()
    {
        var capturedModels = new List<string>();
        int call = 0;

        var handler = new StubHandler(body =>
        {
            call++;
            var json = JsonNode.Parse(body)!.AsObject();
            capturedModels.Add(json["model"]!.GetValue<string>());

            if (call <= 4)
            {
                return $$"""
                {
                  "id": "m_{{call}}",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_fail_{{call}}", "name": "delete_routine", "input": { "name_or_id": "missing" } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 50 }
                }
                """;
            }

            return """
            {
              "id": "m_5",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Finished on Haiku." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 50 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var approvalSpy = new FakeApprovalService(approve: false);
        var settings = new AppSettings
        {
            Model = "claude-haiku-5-5",
            EnableModelEscalation = true,
            EscalationModel = "claude-sonnet-4-6",
            EscalationFailureThreshold = 2,
            AskBeforeEscalating = true
        };

        var controller = new AgentController(
            settings,
            new FakeCapture(),
            new FakeUia(),
            new InputService(),
            new FakeOverlay(),
            client,
            approvalService: approvalSpy,
            apiKeyProvider: () => "sk-ant-test",
            routineService: new RoutineService(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"esc-deny-{Guid.NewGuid():N}.json")));

        await controller.RunAsync("Retry task", dryRun: false, IntPtr.Zero, CancellationToken.None);

        // Prompted exactly once despite 4 consecutive failures, and never switched away from Haiku
        Assert.Single(approvalSpy.Requests);
        Assert.All(capturedModels, m => Assert.Equal("claude-haiku-5-5", m));
    }

    private sealed class FakeApprovalService(bool approve) : IApprovalService
    {
        public List<ApprovalRequest> Requests { get; } = new();
        public Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new ApprovalDecision(approve, approve ? "Approved" : "Denied"));
        }
    }

    private sealed class StubHandler(Func<string, string> fn) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fn(body), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeOverlay : IOverlayPresenter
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

    private sealed class FakeCapture : IScreenCaptureService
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

    private sealed class FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "chrome", WindowTitle = "Browser", Elements = [] });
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
