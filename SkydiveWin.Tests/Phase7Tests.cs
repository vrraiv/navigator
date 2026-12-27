using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase7Tests
{
    [Fact]
    public void WidgetBridgePolicy_CopyTextStripsTrailingNewlinesFlagsMultilineAndCapsSize()
    {
        // Trailing newline stripped -> single-line, no terminal auto-execution!
        var single = WidgetBridgePolicy.ValidateAndParse("""{"action":"copyText","text":"dotnet build\r\n\n"}""");
        Assert.Equal(WidgetBridgeActionKind.CopyText, single.Kind);
        Assert.Equal("dotnet build", single.CopyText);
        Assert.False(single.RequiresMultilineConfirmation);
        Assert.Equal("dotnet build", single.ToastPreview);

        // Multi-line requires explicit confirmation + 60-char toast preview + multi-line ConfirmPreview
        string multiText = "line 1 with enough text to exceed sixty characters easily here\nline 2\u0007bell\nline 3\nline 4\nline 5\nline 6\nline 7\n";
        var multi = WidgetBridgePolicy.ValidateAndParse(System.Text.Json.JsonSerializer.Serialize(new { action = "copyText", text = multiText }));
        Assert.Equal(WidgetBridgeActionKind.CopyText, multi.Kind);
        Assert.True(multi.RequiresMultilineConfirmation);
        Assert.True(multi.ToastPreview!.Length <= WidgetBridgePolicy.MaxToastPreviewChars);
        Assert.Contains("\\x07", multi.ConfirmPreview);
        Assert.Contains("7 total lines", multi.ConfirmPreview);
        Assert.False(multi.CopyText!.EndsWith('\n'));

        // Oversized > 16KB rejected
        string huge = new('a', WidgetBridgePolicy.MaxCopyTextBytes + 100);
        var tooBig = WidgetBridgePolicy.ValidateAndParse(System.Text.Json.JsonSerializer.Serialize(new { action = "copyText", text = huge }));
        Assert.Equal(WidgetBridgeActionKind.Invalid, tooBig.Kind);

        // Direct keystroke insertion action is strictly rejected (cut by security policy)
        var insertAttempt = WidgetBridgePolicy.ValidateAndParse("""{"action":"insertText","text":"rm -rf /"}""");
        Assert.Equal(WidgetBridgeActionKind.Invalid, insertAttempt.Kind);
    }

    [Fact]
    public void WidgetBridgePolicy_PulseHighlightClampsStrictlyToAnchorAndTagsWidgetTitle()
    {
        // Overlapping rect gets clamped cleanly inside anchor [100..900, 100..700]
        bool ok = WidgetBridgePolicy.TryClampPhysicalRectToAnchor(
            reqLeft: 50, reqTop: 80, reqWidth: 200, reqHeight: 100,
            anchorLeft: 100, anchorTop: 100, anchorRight: 900, anchorBottom: 700,
            out int cL, out int cT, out int cW, out int cH);

        Assert.True(ok);
        Assert.Equal(100, cL);
        Assert.Equal(100, cT);
        Assert.Equal(150, cW);
        Assert.Equal(80, cH);

        // Rect completely outside anchored window is strictly rejected (anti-spoofing)
        bool outside = WidgetBridgePolicy.TryClampPhysicalRectToAnchor(
            reqLeft: 1200, reqTop: 800, reqWidth: 200, reqHeight: 100,
            anchorLeft: 100, anchorTop: 100, anchorRight: 900, anchorBottom: 700,
            out _, out _, out _, out _);
        Assert.False(outside);

        // Tagged label always attributes widget title and rejects "Navigator" spoofing
        string tagged = WidgetBridgePolicy.FormatTaggedHighlightLabel("Hybrid Explorer", "Step 2");
        Assert.Equal("[Hybrid Explorer] Step 2", tagged);
        string antiSpoof = WidgetBridgePolicy.FormatTaggedHighlightLabel("Navigator", "Click Here");
        Assert.Equal("[Widget] Click Here", antiSpoof);

        // pulseHighlight JSON parsing enforces finite coordinates and dedicated bridge accent
        var validPulse = WidgetBridgePolicy.ValidateAndParse("""{"action":"pulseHighlight","x":420,"y":260,"width":140,"height":50,"label":"Term A","color":"cyan"}""");
        Assert.Equal(WidgetBridgeActionKind.PulseHighlight, validPulse.Kind);
        Assert.Equal(420, validPulse.ModelX);
        Assert.Equal(260, validPulse.ModelY);
        Assert.Equal(OverlayAccent.Scroll, validPulse.Accent); // Never masquerades as native cyan click accent

        var badPulse = WidgetBridgePolicy.ValidateAndParse("""{"action":"pulseHighlight","x":99999,"y":200}""");
        Assert.Equal(WidgetBridgeActionKind.Invalid, badPulse.Kind);
    }

    [Fact]
    public void WidgetBridgePolicy_RateLimiterEnforcesCooldownAndSlidingWindow()
    {
        var policy = new WidgetBridgePolicy();
        var t0 = new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);

        Assert.True(policy.TryConsumeRateLimit(t0));
        // Cooldown (<350ms) rejected
        Assert.False(policy.TryConsumeRateLimit(t0.AddMilliseconds(100)));

        // Up to MaxActionsPerWindow (5) allowed within 10s window
        Assert.True(policy.TryConsumeRateLimit(t0.AddSeconds(1)));
        Assert.True(policy.TryConsumeRateLimit(t0.AddSeconds(2)));
        Assert.True(policy.TryConsumeRateLimit(t0.AddSeconds(3)));
        Assert.True(policy.TryConsumeRateLimit(t0.AddSeconds(4)));
        // 6th inside 10s window rejected
        Assert.False(policy.TryConsumeRateLimit(t0.AddSeconds(5)));

        // After 10s window rolls past t0, allowed again
        Assert.True(policy.TryConsumeRateLimit(t0.AddSeconds(11)));
    }

    [Fact]
    public void ArtifactHtmlSandbox_OuterShellGatesBridgeOnFrameSourceAndUserActivation()
    {
        string shell = ArtifactHtmlSandbox.BuildOuterShellHtml("<button onclick=\"NavigatorBridge.copyText('hi')\">Copy</button>");
        Assert.Contains("ev.source !== frame.contentWindow", shell);
        Assert.Contains("navigator.userActivation", shell);
        Assert.Contains("copyText", shell);
        Assert.Contains("pulseHighlight", shell);
        Assert.DoesNotContain("insertText", shell, StringComparison.OrdinalIgnoreCase);

        // Standalone export must contain ZERO chrome.webview references and ZERO bridge listener
        string exported = ArtifactHtmlSandbox.BuildStandaloneExportHtml("Test", "<div>hi</div>");
        Assert.DoesNotContain("chrome.webview", exported, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("__navBridge", exported, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RoutineService_PersistsValidatesMatchesVoiceAndSkipsCorruptEntries()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"nav-routines-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new RoutineService(tmpFile);
            var saved = svc.SaveRoutine(new RoutineDraft(
                "Morning Setup",
                "morning setup",
                "Open Slack, check unread messages, and open today's calendar.",
                ["Focus Slack", "Summarize unread mentions", "Open Google Calendar"]));

            Assert.Equal("morning-setup", saved.Id);
            Assert.Single(svc.ListRoutines());

            // Reload from disk validates schema cleanly
            var reloaded = new RoutineService(tmpFile);
            Assert.Single(reloaded.ListRoutines());
            Assert.Equal("Morning Setup", reloaded.ListRoutines()[0].Name);

            // Voice trigger matching (both direct phrase and "run ..." prefix, ignoring punctuation)
            Assert.NotNull(reloaded.TryMatchVoiceTrigger("Run morning setup."));
            Assert.NotNull(reloaded.TryMatchVoiceTrigger("morning setup!"));
            Assert.NotNull(reloaded.TryMatchVoiceTrigger("start routine morning setup"));
            Assert.Null(reloaded.TryMatchVoiceTrigger("open notepad"));

            // Execution instruction is plain-English with safety reminder
            string instr = reloaded.BuildExecutionInstruction(saved);
            Assert.Contains("Morning Setup", instr);
            Assert.Contains("1. Focus Slack", instr);
            Assert.Contains("approval", instr, StringComparison.OrdinalIgnoreCase);

            // Delete removes from disk
            Assert.True(reloaded.DeleteRoutine("morning setup"));
            Assert.Empty(reloaded.ListRoutines());

            // Non-ASCII name produces deterministic routine- hash id (never widget-...)
            var nonAscii = reloaded.SaveRoutine(new RoutineDraft("朝のルーチン", "朝のルーチン", "Check mail.", []));
            Assert.StartsWith("routine-", nonAscii.Id);
            Assert.True(reloaded.DeleteRoutine(nonAscii.Id));

            // Corrupt JSON backs up to .corrupt instead of silently losing the file
            File.WriteAllText(tmpFile, "{ not valid json !!!");
            var corruptReload = new RoutineService(tmpFile);
            Assert.Empty(corruptReload.ListRoutines());
            Assert.True(File.Exists(tmpFile + ".corrupt"));

            // Enforces 50-routine cap with explicit error instead of silent eviction
            for (int i = 0; i < RoutineService.MaxRoutines; i++)
            {
                corruptReload.SaveRoutine(new RoutineDraft($"Routine {i}", $"routine {i}", $"Goal {i}", []));
            }
            Assert.Throws<InvalidOperationException>(() =>
                corruptReload.SaveRoutine(new RoutineDraft("Routine 51", "routine 51", "Overflow", [])));
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
            try { File.Delete(tmpFile + ".corrupt"); } catch { }
        }
    }

    [Fact]
    public void RoutineService_SanitizesADraftBeforeItIsSaved()
    {
        var steps = new List<string> { "  open the report  ", "", "export\nas PDF", new string('x', 500) };
        steps.AddRange(Enumerable.Repeat("extra step", 20));
        var draft = new RoutineDraft("  Weekly\n report  ", "", "  Open the report\tand export it  ", steps);

        RoutineDraft clean = RoutineService.ValidateAndSanitizeDraft(draft);

        Assert.Equal("Weekly report", clean.Name);           // one line, trimmed
        Assert.Equal("Weekly report", clean.TriggerPhrase);  // an empty trigger falls back to the name
        Assert.Equal("Open the report and export it", clean.Goal);
        Assert.Equal("open the report", clean.Steps[0]);
        Assert.Equal("export as PDF", clean.Steps[1]);       // the empty step is dropped, the line break removed
        Assert.Equal(RoutineService.MaxStepLength, clean.Steps[2].Length);
        Assert.Equal(RoutineService.MaxStepsCount, clean.Steps.Count);

        Assert.Throws<ArgumentException>(() => RoutineService.ValidateAndSanitizeDraft(draft with { Name = "  \n " }));
        Assert.Throws<ArgumentException>(() => RoutineService.ValidateAndSanitizeDraft(draft with { Goal = "" }));
    }

    [Fact]
    public async Task AgentController_SaveRoutineRequiresExplicitUserConfirmationAndRespectsEdits()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"nav-routines-ctrl-{Guid.NewGuid():N}.json");
        try
        {
            var routineSvc = new RoutineService(tmpFile);
            int calls = 0;

            var handler = new Phase7StubHandler(_ =>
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
                          "id": "t_save",
                          "name": "save_routine",
                          "input": {
                            "name": "Clean Desktop",
                            "trigger_phrase": "clean desktop",
                            "goal": "Move old installer shortcuts to Recycle Bin.",
                            "steps": ["Inspect desktop shortcuts", "Recycle broken or installer shortcuts"]
                          }
                        }
                      ],
                      "usage": { "input_tokens": 500, "output_tokens": 50 }
                    }
                    """;
                }

                return """
                {
                  "id": "m2",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Done." } }
                  ],
                  "usage": { "input_tokens": 520, "output_tokens": 20 }
                }
                """;
            });

            // 1. User cancels editor -> nothing persisted
            using var client1 = new ClaudeAgentClient(handler);
            var ctrlCancel = new AgentController(
                new AppSettings { Model = "claude-haiku-5-5" },
                new Phase7FakeCapture(),
                new Phase7FakeUia(),
                new InputService(),
                new Phase7FakeOverlay(),
                client1,
                apiKeyProvider: () => "sk-ant-test",
                routineService: routineSvc,
                confirmRoutineSaveAsync: (_, _) => Task.FromResult<RoutineDraft?>(null));

            await ctrlCancel.RunAsync("Save that as Clean Desktop", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Empty(routineSvc.ListRoutines());

            // 2. User edits and approves -> edited draft saved
            calls = 0;
            using var client2 = new ClaudeAgentClient(handler);
            var ctrlApprove = new AgentController(
                new AppSettings { Model = "claude-haiku-5-5" },
                new Phase7FakeCapture(),
                new Phase7FakeUia(),
                new InputService(),
                new Phase7FakeOverlay(),
                client2,
                apiKeyProvider: () => "sk-ant-test",
                routineService: routineSvc,
                confirmRoutineSaveAsync: (draft, _) => Task.FromResult<RoutineDraft?>(
                    draft with { Name = "Tidy Desktop", TriggerPhrase = "tidy desktop" }));

            await ctrlApprove.RunAsync("Save that as Clean Desktop", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Single(routineSvc.ListRoutines());
            Assert.Equal("Tidy Desktop", routineSvc.ListRoutines()[0].Name);
            Assert.Equal("tidy desktop", routineSvc.ListRoutines()[0].TriggerPhrase);
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    private sealed class Phase7StubHandler(Func<string, string> fn) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fn(body), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Phase7FakeOverlay : IOverlayPresenter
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

    private sealed class Phase7FakeCapture : IScreenCaptureService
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

    private sealed class Phase7FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "explorer", WindowTitle = "Desktop", Elements = [] });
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
