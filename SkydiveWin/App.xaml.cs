using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class App : Application
{
    private ClaudeAgentClient? _claudeClient;
    private VoiceService? _voiceService;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var settings = AppSettings.Load();
        var screenCapture = new ScreenCaptureService(settings.JpegQuality, settings.CaptureMaxLongEdge);
        var uiAutomation = new UiAutomationService(settings.MaxUiElements);
        var inputService = new InputService();
        _claudeClient = new ClaudeAgentClient();
        _voiceService = new VoiceService(settings.WhisperModel);

        var mainWindow = new MainWindow(settings, agentController: null, voiceService: _voiceService);
        var approvalService = new OverlayApprovalService(mainWindow.KillSwitch);
        var agentController = new AgentController(
            settings,
            screenCapture,
            uiAutomation,
            inputService,
            mainWindow.Overlay,
            _claudeClient,
            approvalService: approvalService);

        mainWindow.AttachAgentController(agentController);
        MainWindow = mainWindow;
        mainWindow.Show();

        if (e.Args.Contains("--verify-overlay", StringComparer.OrdinalIgnoreCase))
        {
            await RunSelfVerificationSuiteAsync(mainWindow, settings, screenCapture, uiAutomation, e.Args);
        }
        else if (e.Args.Contains("--verify-live", StringComparer.OrdinalIgnoreCase))
        {
            await RunLiveApiDryRunVerificationAsync(mainWindow, agentController, settings, e.Args);
        }
    }

    private static async Task RunLiveApiDryRunVerificationAsync(
        MainWindow mainWindow,
        AgentController agentController,
        AppSettings settings,
        string[] args)
    {
        await Task.Delay(300);

        var logs = new List<string>();
        agentController.LogMessage += msg => logs.Add(msg);

        int exitCode = 0;
        string statusSummary;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            await agentController.RunAsync(
                "Across 3 separate turns (strictly ONE draw_annotation call per turn), highlight 3 different visible areas or controls on screen with short labels. Then on turn 4, call done with a one-sentence summary.",
                dryRun: true,
                preferredTargetWindow: IntPtr.Zero,
                cancellationToken: cts.Token);

            var u = agentController.SessionUsage;
            statusSummary = $"LIVE_OK Model={settings.Model} In={u.InputTokens} CacheWrite={u.CacheCreationInputTokens} CacheRead={u.CacheReadInputTokens} Out={u.OutputTokens} Cost=${u.EstimatedCostUsd:F5}";
        }
        catch (Exception ex)
        {
            exitCode = 1;
            statusSummary = $"LIVE_ERROR Model={settings.Model} Error={ex.Message}";
        }

        logs.Add(statusSummary);
        string report = string.Join(Environment.NewLine, logs);

        string? outFile = args
            .SkipWhile(a => !a.Equals("--verify-out", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(outFile))
        {
            File.WriteAllText(outFile, report);
        }

        Console.WriteLine(report);
        Current.Shutdown(exitCode);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _voiceService?.Dispose();
        _claudeClient?.Dispose();
        base.OnExit(e);
    }

    private static async Task RunSelfVerificationSuiteAsync(
        MainWindow mainWindow,
        AppSettings settings,
        ScreenCaptureService screenCapture,
        UiAutomationService uiAutomation,
        string[] args)
    {
        await Task.Delay(250);

        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int testX = bounds.Left + bounds.Width / 2;
        int testY = bounds.Top + bounds.Height / 2;

        // 1. Verify click-through overlay + Win32 hit-test pass-through
        mainWindow.Overlay.ShowTargetHighlight(testX, testY, "Click-Through Test", OverlayAccent.Click, 900);
        mainWindow.Overlay.ShowBoundingBox(testX - 100, testY - 60, 200, 120, "Test Box", OverlayAccent.Annotation, 900);
        mainWindow.Overlay.UpdateStatus(AgentRunState.Thinking, 0.0012, isDryRun: true);
        await Task.Delay(180);

        IntPtr hitHwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = testX, Y = testY });
        bool clickThroughStyleOk = mainWindow.Overlay.IsClickThroughEnabled;
        bool hitPassThroughOk = hitHwnd != mainWindow.Overlay.Handle;
        bool hookOk = mainWindow.KillSwitch.IsHookInstalled;
        bool excludeEnableOk = mainWindow.SetCaptureExclusion(exclude: true) && mainWindow.IsExcludedFromCapture;
        bool excludeDisableOk = mainWindow.SetCaptureExclusion(exclude: false) && !mainWindow.IsExcludedFromCapture;
        bool excludeCaptureOk = excludeEnableOk && excludeDisableOk;

        double launchWidth = mainWindow.ActualWidth;
        double launchHeight = mainWindow.ActualHeight;
        bool buttonsReachableAtLaunch = mainWindow.AreWindowControlsFullyWithinViewport();

        mainWindow.Width = mainWindow.MinWidth;
        await Task.Delay(60);
        bool buttonsReachableAtMinWidth = mainWindow.AreWindowControlsFullyWithinViewport();
        bool windowControlsOk = buttonsReachableAtLaunch && buttonsReachableAtMinWidth;

        // 2. Verify ScreenCaptureService (aspect-preserving JPEG, pixel diff, DPI coordinate round-trip)
        screenCapture.ResetDiffBaseline();
        var frame1 = screenCapture.CapturePrimaryMonitor();
        var frame2 = screenCapture.CapturePrimaryMonitor();
        bool jpegValid = frame1.JpegBytes.Length > 2048 && frame1.JpegBytes[0] == 0xFF && frame1.JpegBytes[1] == 0xD8;
        int midModelX = frame1.ScaleMap.TargetWidth / 2;
        int midModelY = frame1.ScaleMap.TargetHeight / 2;
        var (mappedPhysX, mappedPhysY) = frame1.ScaleMap.ModelToPhysical(midModelX, midModelY);
        bool coordRoundTripOk = Math.Abs(mappedPhysX - testX) <= 2 && Math.Abs(mappedPhysY - testY) <= 2;

        // 3. Verify UiAutomationService foreground interactive element extraction (<= 60 elements)
        var uiContext = await uiAutomation.ExtractForegroundContextAsync(frame1.ScaleMap, IntPtr.Zero, CancellationToken.None);
        bool uiaCapOk = uiContext.Elements.Count <= settings.MaxUiElements;

        // 4. Verify InputService 64-bit Win32 INPUT struct alignment (must be 40 bytes on x64)
        int expectedInputBytes = IntPtr.Size == 8 ? 40 : 28;
        bool inputStructSizeOk = InputService.NativeInputStructByteSize == expectedInputBytes;

        // 5. Verify ClaudeAgentClient + AgentController 4-turn Dry Run loop
        //    (prompt caching + append-only thinking block preservation + context_management + effort)
        bool promptCacheVerified = false;
        bool contextMgmtVerified = false;
        bool thinkingPreservedInHistory = false;
        int capturedRequests = 0;
        var mockHandler = new StubAnthropicHandler(reqBody =>
        {
            capturedRequests++;
            var json = JsonNode.Parse(reqBody)!.AsObject();
            bool hasSysCache = json["system"]?[0]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
            var toolsArr = json["tools"]?.AsArray();
            bool hasToolCache = toolsArr is not null
                             && toolsArr.Count == 15
                             && toolsArr[^1]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
            promptCacheVerified = hasSysCache && hasToolCache;
            contextMgmtVerified = json["context_management"]?["edits"]?[0]?["type"]?.GetValue<string>() == "clear_tool_uses_20250919";

            if (capturedRequests >= 2 && json["messages"] is JsonArray msgs)
            {
                foreach (var m in msgs)
                {
                    if (m?["role"]?.GetValue<string>() == "assistant" && m["content"] is JsonArray arr)
                    {
                        if (arr.Any(b => b?["type"]?.GetValue<string>() == "thinking"))
                        {
                            thinkingPreservedInHistory = true;
                        }
                    }
                }
            }

            if (capturedRequests < 4)
            {
                return $$"""
                {
                  "id": "msg_test_{{capturedRequests}}",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "thinking", "thinking": "", "signature": "sig_bound_to_prefix_{{capturedRequests}}" },
                    { "type": "text", "text": "Step {{capturedRequests}} preview." },
                    { "type": "tool_use", "id": "toolu_test_{{capturedRequests}}", "name": "click", "input": { "x": {{midModelX}}, "y": {{midModelY}}, "label": "Target {{capturedRequests}}" } }
                  ],
                  "usage": {
                    "input_tokens": 900,
                    "output_tokens": 65,
                    "cache_creation_input_tokens": {{(capturedRequests == 1 ? 1400 : 0)}},
                    "cache_read_input_tokens": {{(capturedRequests == 1 ? 0 : 1400)}}
                  }
                }
                """;
            }

            return """
            {
              "id": "msg_test_4",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "thinking", "thinking": "", "signature": "sig_bound_to_prefix_4" },
                { "type": "tool_use", "id": "toolu_test_4", "name": "done", "input": { "summary": "4-turn Dry-run preview verified." } }
              ],
              "usage": {
                "input_tokens": 850,
                "output_tokens": 40,
                "cache_creation_input_tokens": 0,
                "cache_read_input_tokens": 1400
              }
            }
            """;
        });

        using var testClient = new ClaudeAgentClient(mockHandler);
        var testController = new AgentController(
            settings,
            screenCapture,
            uiAutomation,
            new InputService(),
            mainWindow.Overlay,
            testClient,
            apiKeyProvider: () => "sk-ant-verify-stub");

        await testController.RunAsync("Preview 4 steps", dryRun: true, IntPtr.Zero, CancellationToken.None);
        bool dryRunLoopOk = capturedRequests == 4
                         && promptCacheVerified
                         && contextMgmtVerified
                         && thinkingPreservedInHistory
                         && testController.SessionUsage.CacheReadInputTokens == 4200
                         && testController.SessionUsage.EstimatedCostUsd > 0;

        bool allPassed = clickThroughStyleOk
                      && hitPassThroughOk
                      && hookOk
                      && excludeCaptureOk
                      && windowControlsOk
                      && jpegValid
                      && coordRoundTripOk
                      && uiaCapOk
                      && inputStructSizeOk
                      && dryRunLoopOk;

        var report = string.Join(Environment.NewLine, new[]
        {
            $"AllPassed={allPassed}",
            $"ClickThroughStyles={clickThroughStyleOk}",
            $"WindowFromPointPassedThrough={hitPassThroughOk} (Overlay=0x{mainWindow.Overlay.Handle:X}, Hit=0x{hitHwnd:X})",
            $"KillSwitchHookInstalled={hookOk}",
            $"MainWindowExcludedFromCapture={excludeCaptureOk}",
            $"WindowControlsReachable={windowControlsOk} (launch={launchWidth:F0}x{launchHeight:F0}:{buttonsReachableAtLaunch}, minWidth={mainWindow.MinWidth:F0}:{buttonsReachableAtMinWidth})",
            $"JpegCapture{frame1.ScaleMap.TargetWidth}x{frame1.ScaleMap.TargetHeight}Valid={jpegValid} ({frame1.JpegBytes.Length} bytes, consecutiveDiff={frame2.DiffFromPrevious:P3})",
            $"CoordinateMappingOk={coordRoundTripOk} (({midModelX},{midModelY})->({mappedPhysX},{mappedPhysY}) on {bounds.Width}x{bounds.Height})",
            $"UiAutomationExtractOk={uiaCapOk} (window='{uiContext.WindowTitle}', proc='{uiContext.ProcessName}', elements={uiContext.Elements.Count})",
            $"SendInputStructSizeOk={inputStructSizeOk} ({InputService.NativeInputStructByteSize} bytes)",
            $"DryRunAgentLoopAndPromptCacheOk={dryRunLoopOk} (turns={capturedRequests}, cachedRead={testController.SessionUsage.CacheReadInputTokens}, cost=${testController.SessionUsage.EstimatedCostUsd:F5})"
        });

        string? outFile = args
            .SkipWhile(a => !a.Equals("--verify-out", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(outFile))
        {
            File.WriteAllText(outFile, report);
        }

        Console.WriteLine(report);
        Current.Shutdown(allPassed ? 0 : 1);
    }

    private sealed class StubAnthropicHandler : HttpMessageHandler
    {
        private readonly Func<string, string> _responder;

        public StubAnthropicHandler(Func<string, string> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            string replyJson = _responder(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(replyJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
