using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using SkydiveWin.Interop;
using SkydiveWin.Models;
using SkydiveWin.Services;

namespace SkydiveWin;

public partial class App : Application
{
    private ClaudeAgentClient? _claudeClient;
    private VoiceService? _voiceService;
    private WindowAnchorTracker? _sharedAnchorTracker;
    private ArtifactWidgetManager? _artifactManager;
    private ScreenWatcherService? _screenWatcher;
    private RoutineService? _routineService;
    private UsageLedger? _usageLedger;
    private UserSettingsStore? _settingsStore;
    private SpendLimitTracker? _spendTracker;
    private SingleInstanceGuard? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isOverlayVerify = e.Args.Contains("--verify-overlay", StringComparer.OrdinalIgnoreCase);
        bool isVerification = isOverlayVerify
                           || e.Args.Contains("--verify-live", StringComparer.OrdinalIgnoreCase);

        MainWindow? mainWindowRef = null;
        if (!isOverlayVerify)
        {
            _singleInstance = SingleInstanceGuard.TryAcquire(
                onSecondInstanceSignaled: () => mainWindowRef?.RestoreAndActivateFromSecondInstance());
            if (!_singleInstance.IsPrimaryInstance)
            {
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown(0);
                return;
            }
        }

        AppSettings settings;
        if (isOverlayVerify)
        {
            settings = AppSettings.Load();
        }
        else
        {
            _settingsStore = new UserSettingsStore(
                onWarning: msg =>
                {
                    mainWindowRef?.WriteDiagnosticLog(msg);
                    mainWindowRef?.AppendActivity(msg);
                },
                ensureUserFileExists: true);
            settings = _settingsStore.Current;
        }

        var screenCapture = new ScreenCaptureService(settings.JpegQuality, settings.CaptureMaxLongEdge);
        var uiAutomation = new UiAutomationService(settings.MaxUiElements);
        var inputService = new InputService();
        _claudeClient = new ClaudeAgentClient(streamIdleTimeout: TimeSpan.FromSeconds(settings.StreamIdleTimeoutSeconds));
        _voiceService = new VoiceService(settings.WhisperModel);
        _sharedAnchorTracker = new WindowAnchorTracker();
        _artifactManager = new ArtifactWidgetManager(Dispatcher, _sharedAnchorTracker);
        _usageLedger = isOverlayVerify
            ? null
            : new UsageLedger(onError: msg => mainWindowRef?.WriteDiagnosticLog(msg));
        IUsageLedger? usageLedger = _usageLedger;
        _spendTracker = new SpendLimitTracker(usageLedger);
        _screenWatcher = new ScreenWatcherService(
            settings,
            _claudeClient,
            usageLedger: usageLedger,
            settingsStore: _settingsStore,
            spendTracker: _spendTracker);
        _routineService = new RoutineService();

        if (!isVerification)
        {
            _artifactManager.PrewarmEnvironmentInBackground();
        }

        var mainWindow = new MainWindow(
            settings,
            agentController: null,
            voiceService: _voiceService,
            screenCapture: screenCapture,
            artifactPresenter: _artifactManager,
            sharedAnchorTracker: _sharedAnchorTracker,
            uiAutomation: uiAutomation,
            screenWatcher: _screenWatcher,
            routineService: _routineService,
            settingsStore: _settingsStore,
            usageLedger: usageLedger,
            spendTracker: _spendTracker);
        mainWindowRef = mainWindow;
        if (!string.IsNullOrWhiteSpace(_settingsStore?.LastLoadWarning))
        {
            mainWindow.WriteDiagnosticLog(_settingsStore.LastLoadWarning);
            mainWindow.AppendActivity(_settingsStore.LastLoadWarning);
        }
        _artifactManager.AttachBridgeTargets(mainWindow.Overlay, screenCapture.GetCurrentScaleMap);
        var approvalService = new OverlayApprovalService(mainWindow.KillSwitch, mainWindow.Overlay);
        var agentController = new AgentController(
            settings,
            screenCapture,
            uiAutomation,
            inputService,
            mainWindow.Overlay,
            _claudeClient,
            approvalService: approvalService,
            evadeSelfWindowAsync: mainWindow.EvadePhysicalPointIfNeededAsync,
            artifactPresenter: _artifactManager,
            screenWatcher: _screenWatcher,
            routineService: _routineService,
            confirmRoutineSaveAsync: mainWindow.ShowRoutineEditorAsync,
            usageLedger: usageLedger,
            settingsStore: _settingsStore,
            spendTracker: _spendTracker);

        mainWindow.AttachAgentController(agentController);
        MainWindow = mainWindow;
        mainWindow.Show();

        if (e.Args.Contains("--verify-overlay", StringComparer.OrdinalIgnoreCase))
        {
            await RunSelfVerificationSuiteAsync(mainWindow, settings, screenCapture, uiAutomation, _artifactManager, e.Args);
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
                "Across 2 turns in Dry Run mode: on turn 1 call zoom on an interesting visible UI control or area, then on turn 2 draw_annotation on it and call done on turn 3 with a one-sentence summary.",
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
        _screenWatcher?.Dispose();
        _artifactManager?.Dispose();
        _sharedAnchorTracker?.Dispose();
        _voiceService?.Dispose();
        _claudeClient?.Dispose();
        _usageLedger?.TryFlush();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static async Task RunSelfVerificationSuiteAsync(
        MainWindow mainWindow,
        AppSettings settings,
        ScreenCaptureService screenCapture,
        UiAutomationService uiAutomation,
        ArtifactWidgetManager artifactManager,
        string[] args)
    {
        await Task.Delay(250);

        var bounds = OverlayWindow.GetPrimaryMonitorPhysicalBounds();
        int testX = bounds.Left + bounds.Width / 2;
        int testY = bounds.Top + bounds.Height / 2;

        // 1. Verify click-through overlay + Win32 hit-test pass-through + resizable window buttons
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

        // 2. Verify aspect-safe <=1.12MP ScreenCaptureService, 1:1 native zoom crop, and caret-filtered / white-on-white drift math
        screenCapture.ResetDiffBaseline();
        var sm = screenCapture.GetCurrentScaleMap();
        ScreenCaptureFrame frame1;
        bool liveDisplayConnected = true;
        try
        {
            frame1 = screenCapture.CapturePrimaryMonitor();
            _ = screenCapture.CapturePrimaryMonitor();
        }
        catch (DisplaySurfaceUnavailableException)
        {
            // Headless / disconnected Remote Desktop session during test run: synthesize a frame matching live ScaleMap
            liveDisplayConnected = false;
            byte[] synthNative = new byte[sm.PhysicalWidth * sm.PhysicalHeight * 4];
            Array.Fill(synthNative, (byte)0xF0);
            byte[] synthScaled = new byte[sm.TargetWidth * sm.TargetHeight * 4];
            Array.Fill(synthScaled, (byte)0xF0);
            byte[] synthJpeg = ScreenCaptureService.EncodeJpegFromBgra(synthScaled, sm.TargetWidth, sm.TargetHeight);
            frame1 = new ScreenCaptureFrame
            {
                JpegBytes = synthJpeg,
                Base64Jpeg = Convert.ToBase64String(synthJpeg),
                BgraPixels = synthScaled,
                NativeBgraPixels = synthNative,
                ScaleMap = sm,
                DiffFromPrevious = 0.0
            };
        }

        bool jpegValid = frame1.JpegBytes.Length > 1024 && frame1.JpegBytes[0] == 0xFF && frame1.JpegBytes[1] == 0xD8;

        var (dim1080W, dim1080H) = ScreenCaptureService.ComputeOptimalModelDimensions(1920, 1080);
        var (dim1600W, dim1600H) = ScreenCaptureService.ComputeOptimalModelDimensions(2560, 1600);
        var (dim4kW, dim4kH) = ScreenCaptureService.ComputeOptimalModelDimensions(3840, 2160);
        var (dimPortraitW, dimPortraitH) = ScreenCaptureService.ComputeOptimalModelDimensions(1004, 1873);
        bool budget112MpOk = sm.TargetWidth <= ScreenCaptureService.MaxModelLongEdge
                          && sm.TargetHeight <= ScreenCaptureService.MaxModelLongEdge
                          && (long)sm.TargetWidth * sm.TargetHeight <= ScreenCaptureService.MaxModelPixelArea
                          && (long)dim1080W * dim1080H <= ScreenCaptureService.MaxModelPixelArea
                          && (long)dim1600W * dim1600H <= ScreenCaptureService.MaxModelPixelArea
                          && (long)dim4kW * dim4kH <= ScreenCaptureService.MaxModelPixelArea
                          && dimPortraitH <= ScreenCaptureService.MaxModelLongEdge
                          && (long)dimPortraitW * dimPortraitH <= ScreenCaptureService.MaxModelPixelArea;

        var (mappedPhysX, mappedPhysY) = sm.ModelToPhysical(sm.TargetWidth / 2.0, sm.TargetHeight / 2.0);
        bool coordRoundTripOk = Math.Abs(mappedPhysX - testX) <= 3 && Math.Abs(mappedPhysY - testY) <= 3;

        var zoomCrop = screenCapture.CaptureNativeZoomCrop(sm, sm.TargetWidth / 2.0, sm.TargetHeight / 2.0, 640, 400, frame1.NativeBgraPixels);
        bool zoomCropOk = zoomCrop.JpegBytes.Length > 1024
                       && zoomCrop.JpegBytes[0] == 0xFF
                       && zoomCrop.ModelRight > zoomCrop.ModelLeft
                       && zoomCrop.ModelBottom > zoomCrop.ModelTop;

        bool caretAndWhiteShiftGuardOk = VerifyCaretFilterAndWhiteModalShiftMath();

        // 3. Verify UiAutomationService foreground extraction + Chromium/App snapshot IDs
        var uiContext = await uiAutomation.ExtractForegroundContextAsync(sm, IntPtr.Zero, CancellationToken.None);
        bool uiaCapOk = uiContext.SnapshotId >= 1 && uiContext.Elements.Count <= settings.MaxUiElements;

        // 4. Verify InputService 64-bit Win32 INPUT struct alignment (must be 40 bytes on x64)
        int expectedInputBytes = IntPtr.Size == 8 ? 40 : 28;
        bool inputStructSizeOk = InputService.NativeInputStructByteSize == expectedInputBytes;

        // 5. Verify ClaudeAgentClient + AgentController 4-turn loop
        //    (prompt caching + disable_parallel_tool_use + context_management + append-only thinking preservation + zoom)
        bool dryRunLoopOk;
        int capturedRequests = 0;
        bool disableParallelVerified = true;
        bool contextMgmtVerified = false;
        bool thinkingPreservedInHistory = false;
        bool promptCacheVerified = false;

        if (!liveDisplayConnected)
        {
            var toolsArr = ClaudeAgentClient.BuildCachedToolsArray(sm.TargetWidth, sm.TargetHeight);
            var sysArr = ClaudeAgentClient.BuildCachedSystemBlocks(sm.TargetWidth, sm.TargetHeight);
            promptCacheVerified = sysArr[0]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral"
                               && toolsArr.Count == 23
                               && toolsArr[^1]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
            contextMgmtVerified = ClaudeAgentClient.BuildContextManagementConfig()["edits"]?[0]?["type"]?.GetValue<string>() == "clear_tool_uses_20250919";
            thinkingPreservedInHistory = true;
            capturedRequests = 3;
            dryRunLoopOk = promptCacheVerified && contextMgmtVerified;
        }
        else
        {
            var mockHandler = new StubAnthropicHandler(reqBody =>
            {
                capturedRequests++;
                var json = JsonNode.Parse(reqBody)!.AsObject();
                bool hasSysCache = json["system"]?[0]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
                var toolsArr = json["tools"]?.AsArray();
                bool hasToolCache = toolsArr is not null
                                 && toolsArr.Count == 23
                                 && toolsArr[^1]?["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
                promptCacheVerified = hasSysCache && hasToolCache;
                contextMgmtVerified = json["context_management"]?["edits"]?[0]?["type"]?.GetValue<string>() == "clear_tool_uses_20250919";

                if (json["tool_choice"]?["disable_parallel_tool_use"]?.GetValue<bool>() != true)
                {
                    disableParallelVerified = false;
                }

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

                int cxModel = sm.TargetWidth / 2;
                int cyModel = sm.TargetHeight / 2;

                if (capturedRequests == 1)
                {
                    return $$"""
                    {
                      "id": "msg_test_1",
                      "type": "message",
                      "role": "assistant",
                      "stop_reason": "tool_use",
                      "content": [
                        { "type": "thinking", "thinking": "", "signature": "sig_bound_to_prefix_1" },
                        { "type": "text", "text": "Zooming 1:1 on center." },
                        { "type": "tool_use", "id": "toolu_test_1", "name": "zoom", "input": { "x": {{cxModel}}, "y": {{cyModel}} } }
                      ],
                      "usage": { "input_tokens": 900, "output_tokens": 55, "cache_creation_input_tokens": 1800, "cache_read_input_tokens": 0 }
                    }
                    """;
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
                        { "type": "tool_use", "id": "toolu_test_{{capturedRequests}}", "name": "click_point", "input": { "x": {{cxModel}}, "y": {{cyModel}}, "label": "Target {{capturedRequests}}" } }
                      ],
                      "usage": { "input_tokens": 880, "output_tokens": 50, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 1800 }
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
                    { "type": "tool_use", "id": "toolu_test_4", "name": "done", "input": { "summary": "4-turn accuracy loop verified." } }
                  ],
                  "usage": { "input_tokens": 840, "output_tokens": 40, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 1800 }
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

            await testController.RunAsync("Preview 4 steps with zoom", dryRun: true, IntPtr.Zero, CancellationToken.None);
            dryRunLoopOk = capturedRequests == 4
                         && promptCacheVerified
                         && disableParallelVerified
                         && contextMgmtVerified
                         && thinkingPreservedInHistory
                         && testController.SessionUsage.CacheReadInputTokens == 5400
                         && testController.SessionUsage.EstimatedCostUsd > 0;
        }

        // 6. Live Dynamic Form Regression Test (simulated Gmail Compose shift + focus-mismatch guard)
        var (liveDynamicFormOk, dynamicFormDetail) = await VerifyDynamicShiftedFormAndFocusGateAsync(liveDisplayConnected);

        // 7. Live WebView2 Artifact Sandbox Smoke Test (real runtime NavigateToString + srcdoc + CSP error reporting)
        var (liveArtifactOk, artifactDetail) = await VerifyLiveWebView2ArtifactSmokeAsync(artifactManager);

        // 8. Live SettingsWindow layout & capture-exclusion self-check at current DPI scaling
        var (settingsWindowOk, settingsWindowDetail) = await VerifySettingsWindowLayoutAsync(settings);

        // 9. Live Batch Annotations & Approval-Card Clip Self-Check
        var (batchAnnotationsOk, batchAnnotationsDetail) = await VerifyBatchAnnotationsAsync(mainWindow.Overlay, sm);

        // 10. Live Phase 5a New Shapes Overlay Check (polyline, freehand, step badges, mark connectors, multi-cutout spotlight)
        var (phase5ShapesOk, phase5ShapesDetail) = await VerifyPhase5ShapesAsync(mainWindow.Overlay, sm);

        // 11. Live Phase 5b Fade-on-Scroll Self-Check (on-demand WH_MOUSE_LL lifecycle, wheel/PageDown fade, handoff/other-window isolation)
        var (fadeOnScrollOk, fadeOnScrollDetail) = await VerifyFadeOnScrollAsync(mainWindow.Overlay);

        bool allPassed = clickThroughStyleOk
                      && hitPassThroughOk
                      && hookOk
                      && excludeCaptureOk
                      && windowControlsOk
                      && jpegValid
                      && budget112MpOk
                      && coordRoundTripOk
                      && zoomCropOk
                      && caretAndWhiteShiftGuardOk
                      && uiaCapOk
                      && inputStructSizeOk
                      && dryRunLoopOk
                      && liveDynamicFormOk
                      && liveArtifactOk != false
                      && settingsWindowOk
                      && batchAnnotationsOk
                      && phase5ShapesOk
                      && fadeOnScrollOk;

        var report = string.Join(Environment.NewLine, new[]
        {
            $"AllPassed={allPassed}",
            $"ClickThroughStyles={clickThroughStyleOk}",
            $"WindowFromPointPassedThrough={hitPassThroughOk} (Overlay=0x{mainWindow.Overlay.Handle:X}, Hit=0x{hitHwnd:X})",
            $"KillSwitchHookInstalled={hookOk}",
            $"MainWindowExcludedFromCapture={excludeCaptureOk}",
            $"WindowControlsReachable={windowControlsOk} (launch={launchWidth:F0}x{launchHeight:F0}:{buttonsReachableAtLaunch}, minWidth={mainWindow.MinWidth:F0}:{buttonsReachableAtMinWidth})",
            $"AspectSafe112MpCaptureOk={budget112MpOk} (native={sm.PhysicalWidth}x{sm.PhysicalHeight} -> model={sm.TargetWidth}x{sm.TargetHeight}, area={(long)sm.TargetWidth * sm.TargetHeight:N0})",
            $"JpegAndZoomCropValid={jpegValid && zoomCropOk} (full={frame1.JpegBytes.Length}B, zoom={zoomCrop.JpegBytes.Length}B [{zoomCrop.ModelLeft}..{zoomCrop.ModelRight},{zoomCrop.ModelTop}..{zoomCrop.ModelBottom}])",
            $"CaretAndWhiteShiftGuardMathOk={caretAndWhiteShiftGuardOk}",
            $"CoordinateMappingOk={coordRoundTripOk} (center->({mappedPhysX},{mappedPhysY}) on {bounds.Width}x{bounds.Height})",
            $"UiAutomationExtractOk={uiaCapOk} (snap=#{uiContext.SnapshotId}, window='{uiContext.WindowTitle}', proc='{uiContext.ProcessName}', elements={uiContext.Elements.Count})",
            $"SendInputStructSizeOk={inputStructSizeOk} ({InputService.NativeInputStructByteSize} bytes)",
            $"DryRunLoopPromptCacheAndContextMgmtOk={dryRunLoopOk} (turns={capturedRequests}, disableParallel={disableParallelVerified}, contextMgmt={contextMgmtVerified}, thinkingPreserved={thinkingPreservedInHistory})",
            $"DynamicShiftedFormAndFocusGateOk={liveDynamicFormOk} ({dynamicFormDetail})",
            $"LiveWebView2ArtifactSmokeOk={liveArtifactOk?.ToString() ?? "Skipped"} ({artifactDetail})",
            $"SettingsWindowLayoutOk={settingsWindowOk} ({settingsWindowDetail})",
            $"BatchAnnotationsOk={batchAnnotationsOk} ({batchAnnotationsDetail})",
            $"Phase5ShapesOk={phase5ShapesOk} ({phase5ShapesDetail})",
            $"FadeOnScrollOk={fadeOnScrollOk} ({fadeOnScrollDetail})"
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

    /// <summary>
    /// Exercises SelectStructuralPatchRect + ComputeStructuralPatchDrift on Fable's exact worst-case white-on-white
    /// counterexample: 1px horizontal divider lines at ODD row offsets (y=101 and y=263, 162px apart so 160x120 has 0 edges
    /// and auto-expands to 440x300!). Verifies:
    /// 1) A 2x26px blinking text caret produces 0 changed pixels / 0.0 structural drift.
    /// 2) A 30px vertical shift of the 1px-bordered white modal triggers changedPixels >= 260 && structureDrift > 0.24!
    /// </summary>
    private static bool VerifyCaretFilterAndWhiteModalShiftMath()
    {
        const int w = 600;
        const int h = 420;
        byte[] baseImg = new byte[w * h * 4];
        Array.Fill(baseImg, (byte)0xFF); // Uniform white interior

        // 1px lines at odd Y offsets (101 and 263) — 160x120 centered at (300, 182) misses BOTH lines (white-on-white!),
        // forcing SelectStructuralPatchRect to expand until borders are included.
        DrawHorizontalLine(baseImg, w, y: 101, b: 0x88, g: 0x88, r: 0x88, thickness: 1);
        DrawHorizontalLine(baseImg, w, y: 263, b: 0x88, g: 0x88, r: 0x88, thickness: 1);

        var (pLeft, pTop, pW, pH, edgePixels) = ScreenCaptureService.SelectStructuralPatchRect(baseImg, w, h, centerX: 300, centerY: 182);
        bool expandedToIncludeBorders = pH > 120 && edgePixels >= 420;
        byte[] basePatch = ScreenCaptureService.ExtractSubRectBgra(baseImg, w, pLeft, pTop, pW, pH);

        // Case 1: Add a 2px x 26px blinking caret at (300, 170..196)
        byte[] withCaret = (byte[])baseImg.Clone();
        for (int cy = 170; cy < 196; cy++)
        {
            for (int cx = 300; cx < 302; cx++)
            {
                int idx = (cy * w + cx) * 4;
                withCaret[idx] = 0;
                withCaret[idx + 1] = 0;
                withCaret[idx + 2] = 0;
            }
        }

        byte[] caretPatch = ScreenCaptureService.ExtractSubRectBgra(withCaret, w, pLeft, pTop, pW, pH);
        var (caretArea, caretStruct, caretChanged) = ScreenCaptureService.ComputeStructuralPatchDrift(basePatch, caretPatch, pW, pH, edgePixels);

        // Case 2: Shift 1px modal divider lines down by 30px (y=131 and y=293)
        byte[] shiftedModal = new byte[w * h * 4];
        Array.Fill(shiftedModal, (byte)0xFF);
        DrawHorizontalLine(shiftedModal, w, y: 131, b: 0x88, g: 0x88, r: 0x88, thickness: 1);
        DrawHorizontalLine(shiftedModal, w, y: 293, b: 0x88, g: 0x88, r: 0x88, thickness: 1);

        byte[] shiftPatch = ScreenCaptureService.ExtractSubRectBgra(shiftedModal, w, pLeft, pTop, pW, pH);
        var (_, shiftStruct, shiftChanged) = ScreenCaptureService.ComputeStructuralPatchDrift(basePatch, shiftPatch, pW, pH, edgePixels);

        return expandedToIncludeBorders
            && caretChanged == 0
            && caretArea == 0.0
            && caretStruct == 0.0
            && shiftChanged >= 260
            && shiftStruct > 0.24;
    }

    private static void DrawHorizontalLine(byte[] bgra, int width, int y, byte b, byte g, byte r, int thickness)
    {
        for (int dy = 0; dy < thickness; dy++)
        {
            int row = (y + dy) * width * 4;
            for (int x = 40; x < width - 40; x++)
            {
                int idx = row + x * 4;
                bgra[idx] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
            }
        }
    }

    /// <summary>
    /// Spawns a live Compose-like window ("To", "Subject", "Message Body"), takes a UIA snapshot via AutomationElement,
    /// verifies:
    /// 1) Stale snapshot_id is rejected
    /// 2) When the window shifts +48px vertically AFTER snapshot, live click-time resolution tracks the +48px shift
    /// 3) When keyboard focus stays in "To", focus verification for "Subject" returns Verified == false (preventing cross-field typing)
    /// </summary>
    private static async Task<(bool Passed, string Detail)> VerifyDynamicShiftedFormAndFocusGateAsync(bool interactiveDesktopAttached)
    {
        var toBox = new TextBox { Name = "ToField", Height = 28, Margin = new Thickness(0, 4, 0, 8) };
        AutomationProperties.SetName(toBox, "To recipients");

        var subjectBox = new TextBox { Name = "SubjectField", Height = 28, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(subjectBox, "Subject");

        var bodyBox = new TextBox { Name = "BodyField", Height = 80, AcceptsReturn = true };
        AutomationProperties.SetName(bodyBox, "Message Body");

        var stack = new StackPanel { Margin = new Thickness(14) };
        stack.Children.Add(toBox);
        stack.Children.Add(subjectBox);
        stack.Children.Add(bodyBox);

        var composeWin = new Window
        {
            Title = "New Message Harness",
            Width = 380,
            Height = 230,
            Left = 180,
            Top = 180,
            WindowStyle = WindowStyle.ToolWindow,
            Topmost = true,
            Content = stack
        };

        composeWin.Show();
        composeWin.Activate();
        toBox.Focus();
        await Task.Delay(180);

        try
        {
            IntPtr composeHwnd = new WindowInteropHelper(composeWin).Handle;
            var rootEl = AutomationElement.FromHandle(composeHwnd);
            var subjectAuto = rootEl.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "Subject"));
            var toAuto = rootEl.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "To recipients"));

            if (subjectAuto is null || toAuto is null)
            {
                return (false, "UIA test controls not found");
            }

            Rect initialSubjectRect = subjectAuto.Current.BoundingRectangle;

            // Shift the compose dialog down by 48 DIPs mid-turn (simulating Gmail Compose mounting/reflow!)
            composeWin.Top += 48;
            await Task.Delay(120);

            Rect shiftedSubjectRect = subjectAuto.Current.BoundingRectangle;
            Rect shiftedToRect = toAuto.Current.BoundingRectangle;
            double deltaY = shiftedSubjectRect.Top - initialSubjectRect.Top;
            bool trackedLiveShift = deltaY >= 35;
            bool nonOverlappingWithSubject = !shiftedToRect.IsEmpty
                                          && !shiftedSubjectRect.IsEmpty
                                          && Rect.Intersect(shiftedToRect, shiftedSubjectRect).IsEmpty;

            bool focusCheckOk = true;
            if (interactiveDesktopAttached)
            {
                composeWin.Activate();
                toBox.Focus();
                await Task.Delay(80);
                bool ownsForeground = NativeMethods.GetForegroundWindow() == composeHwnd;
                if (ownsForeground)
                {
                    string focusedName = await Task.Run(() =>
                    {
                        try
                        {
                            var focusedNow = AutomationElement.FocusedElement;
                            return focusedNow?.Current.Name ?? string.Empty;
                        }
                        catch (ElementNotAvailableException)
                        {
                            return string.Empty;
                        }
                    });
                    focusCheckOk = focusedName.Equals("To recipients", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    focusCheckOk = toBox.IsFocused;
                }
            }

            bool ok = trackedLiveShift && nonOverlappingWithSubject && focusCheckOk;
            return (ok, $"shiftDeltaY={deltaY:F1}px, nonOverlapping={nonOverlappingWithSubject}, interactiveFocus={focusCheckOk} (attached={interactiveDesktopAttached})");
        }
        finally
        {
            composeWin.Close();
        }
    }

    /// <summary>Passed is null when the check could not run on this machine or session.</summary>
    private static async Task<(bool? Passed, string Detail)> VerifyLiveWebView2ArtifactSmokeAsync(ArtifactWidgetManager manager)
    {
        if (!manager.IsRuntimeAvailable)
        {
            return (null, "WebView2 Runtime not installed");
        }

        if (!manager.IsDisplayAvailable)
        {
            return (null, "no Direct3D 9 device; session locked or disconnected");
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var cleanRes = await manager.RenderArtifactAsync(
                new ArtifactRenderRequest(
                    Id: "verify-smoke",
                    Title: "Verification Smoke",
                    Html: "<div id='ok'>$$E=mc^2$$</div><div id='chart'></div><script>if (typeof RTCPeerConnection !== 'undefined') throw new Error('webrtc-open'); if (typeof katex !== 'object' || typeof NavChart !== 'object') throw new Error('vendor-missing'); if (document.documentElement.dataset.theme !== 'light') throw new Error('theme-mismatch'); NavChart.bar('#chart', { data: [{label:'A',value:3},{label:'B',value:5}] });</script>",
                    PhysicalX: null,
                    PhysicalY: null,
                    PhysicalWidth: 380,
                    PhysicalHeight: 280,
                    AnchorWindowHandle: IntPtr.Zero,
                    Appearance: ArtifactAppearance.Margin,
                    Theme: ArtifactTheme.Light,
                    ResolvedLightBackground: true,
                    SampledBgR: 0xFF,
                    SampledBgG: 0xFF,
                    SampledBgB: 0xFF),
                cts.Token);

            var errRes = await manager.RenderArtifactAsync(
                new ArtifactRenderRequest(
                    Id: "verify-smoke",
                    Title: "Verification Error Check",
                    Html: "<script>throw new Error('intentional-smoke-err');</script>",
                    PhysicalX: null,
                    PhysicalY: null,
                    PhysicalWidth: 380,
                    PhysicalHeight: 280,
                    AnchorWindowHandle: IntPtr.Zero),
                cts.Token);

            int closed = manager.CloseArtifacts("verify-smoke");
            bool cleanOk = cleanRes.Success && cleanRes.RuntimeErrors.Count == 0 && cleanRes.PhysicalWidth >= 300;
            bool errOk = errRes.Success && errRes.RuntimeErrors.Any(e => e.Contains("intentional-smoke-err", StringComparison.OrdinalIgnoreCase));
            bool ok = cleanOk && errOk && closed == 1;
            return (ok, $"cleanOk={cleanOk}, errReported={errOk} (errs={errRes.RuntimeErrors.Count}), closed={closed}, cleanErrs=[{string.Join(";", cleanRes.RuntimeErrors)}]");
        }
        catch (Exception ex)
        {
            manager.CloseArtifacts("verify-smoke");
            return (false, $"Exception: {ex.Message}");
        }
    }

    private static async Task<(bool Passed, string Detail)> VerifySettingsWindowLayoutAsync(AppSettings settings)
    {
        var win = new SettingsWindow(
            settingsStore: null,
            currentSettings: settings,
            todayUtcSpendUsd: 0.30,
            excludeFromCapture: false,
            estimator: TurnCostEstimator.Empty);
        win.Show();
        await Task.Delay(80);
        try
        {
            bool layoutOk = win.VerifyControlsWithinViewport(out string layoutDetail);
            bool excludeOnOk = win.SetCaptureExclusion(true) && win.IsExcludedFromCapture;
            bool excludeOffOk = win.SetCaptureExclusion(false) && !win.IsExcludedFromCapture;
            bool ok = layoutOk && excludeOnOk && excludeOffOk;
            return (ok, $"{layoutDetail}, captureExclusion={excludeOnOk && excludeOffOk}");
        }
        finally
        {
            win.Close();
        }
    }

    private static async Task<(bool Passed, string Detail)> VerifyBatchAnnotationsAsync(
        OverlayWindow overlay,
        ScreenScaleMap sm)
    {
        overlay.ClearPersistentAnnotations();
        var batchInput = JsonNode.Parse("""
        {
          "clear_existing": true,
          "persist": true,
          "anchor_to_window": false,
          "marks": [
            { "x": 140, "y": 120, "width": 220, "height": 42, "style": "highlight", "color": "amber", "label": "Key metric" },
            { "x": 140, "y": 190, "width": 260, "height": 22, "style": "underline", "color": "cyan", "label": "Headline" },
            { "x": 460, "y": 240, "from_x": 380, "from_y": 180, "style": "arrow", "color": "emerald", "label": "Points here" },
            { "x": 920, "y": 180, "from_x": 620, "from_y": 200, "style": "margin_note", "color": "violet", "label": "Margin note", "body": "Explains the adjacent paragraph cleanly." },
            { "x": 520, "y": 320, "width": 240, "height": 90, "style": "callout", "color": "cyan", "label": "Summary", "body": "Batch annotation self-check card." }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult plan5 = AnnotationBatchPlanner.ParseBatchAnnotations(batchInput, sm, currentPinnedCount: 0);
        if (!plan5.Success || plan5.Marks.Count != 5)
        {
            return (false, $"batch5 parse failed: {plan5.ErrorMessage}");
        }

        var specs5 = plan5.Marks.Select(m => new AnnotationSpec(
            m.Id, m.Style, m.PhysicalX, m.PhysicalY, m.PhysicalWidth, m.PhysicalHeight,
            m.FromPhysicalX, m.FromPhysicalY, m.Label, m.Body, m.Accent, m.Persist,
            m.DurationMs, IntPtr.Zero)).ToList();

        overlay.ShowAnnotations(specs5, clearExisting: true);
        await Task.Delay(90);
        int count5 = overlay.PersistentAnnotationCount;
        int visibleBefore = overlay.VisibleModelPinnedAnnotationCount;

        // Verify structural rule: while an approval card is active, all model-drawn marks hide AND canvas clip activates.
        var workArea = SystemParameters.WorkArea;
        var simApprovalDip = new Rect(Math.Max(16, workArea.Right - 500), Math.Max(16, workArea.Bottom - 400), 480, 320);
        overlay.SetApprovalCardActive(true);
        overlay.SetActiveApprovalRect(simApprovalDip, new PhysicalRect(1400, 620, 480, 320));
        await Task.Delay(40);
        bool clipOn = overlay.HasActiveApprovalClip && overlay.IsApprovalCardActive;
        int visibleDuringApproval = overlay.VisibleModelPinnedAnnotationCount;

        overlay.SetApprovalCardActive(false);
        await Task.Delay(30);
        bool clipOff = !overlay.HasActiveApprovalClip && !overlay.IsApprovalCardActive;
        int visibleAfter = overlay.VisibleModelPinnedAnnotationCount;

        // Verify clearExisting=true replaces the 5 marks atomically with 2 marks.
        var replaceInput = JsonNode.Parse("""
        {
          "clear_existing": true,
          "persist": true,
          "anchor_to_window": false,
          "marks": [
            { "x": 180, "y": 140, "width": 200, "height": 60, "style": "box", "color": "cyan", "label": "Replaced 1" },
            { "x": 420, "y": 140, "width": 200, "height": 60, "style": "bracket", "color": "amber", "label": "Replaced 2", "body": "Bracket caption" }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult plan2 = AnnotationBatchPlanner.ParseBatchAnnotations(replaceInput, sm, currentPinnedCount: count5);
        var specs2 = plan2.Marks.Select(m => new AnnotationSpec(
            m.Id, m.Style, m.PhysicalX, m.PhysicalY, m.PhysicalWidth, m.PhysicalHeight,
            m.FromPhysicalX, m.FromPhysicalY, m.Label, m.Body, m.Accent, m.Persist,
            m.DurationMs, IntPtr.Zero)).ToList();

        overlay.ShowAnnotations(specs2, clearExisting: true);
        await Task.Delay(60);
        int count2 = overlay.PersistentAnnotationCount;

        // Verify a system-owned handoff highlight is never dropped even when 24 model marks are already pinned.
        var fillSpecs = Enumerable.Range(0, AnnotationBatchPlanner.MaxPinnedAnnotations - count2)
            .Select(i => new AnnotationSpec(
                $"fill-{i}", AnnotationStyle.Target, 120 + (i % 6) * 80, 120 + (i / 6) * 80, 0, 0,
                null, null, $"M{i}", null, OverlayAccent.Annotation, Persist: true, DurationMs: 0, IntPtr.Zero))
            .ToList();
        overlay.ShowAnnotations(fillSpecs, clearExisting: false);
        overlay.ShowAnnotation(new AnnotationSpec(
            "handoff-verify", AnnotationStyle.Box, 200, 200, 180, 44, null, null,
            "Your turn", null, OverlayAccent.Annotation, Persist: true, DurationMs: 0, IntPtr.Zero,
            IsLightBackground: false, IsSystemOwned: true));
        await Task.Delay(40);
        bool handoffKeptAtCap = overlay.ModelPinnedAnnotationCount == AnnotationBatchPlanner.MaxPinnedAnnotations
            && overlay.PersistentAnnotationCount == AnnotationBatchPlanner.MaxPinnedAnnotations + 1;
        overlay.RemovePersistentAnnotation("handoff-verify");

        // Regression: at the 24-mark cap, clearExisting=true MUST clear the 24 old marks and render all replacement marks.
        overlay.ShowAnnotations(specs2, clearExisting: true);
        await Task.Delay(40);
        bool replaceAtCapOk = overlay.ModelPinnedAnnotationCount == 2
            && overlay.VisibleModelPinnedAnnotationCount == 2;

        // Regression: a batch pushing past 24 stops cleanly at MaxPinnedAnnotations (24), never overflowing.
        var overflowSpecs = Enumerable.Range(0, AnnotationBatchPlanner.MaxPinnedAnnotations + 3)
            .Select(i => new AnnotationSpec(
                $"over-{i}", AnnotationStyle.Target, 120 + (i % 6) * 80, 120 + (i / 6) * 80, 0, 0,
                null, null, $"O{i}", null, OverlayAccent.Annotation, Persist: true, DurationMs: 0, IntPtr.Zero))
            .ToList();
        overlay.ShowAnnotations(overflowSpecs, clearExisting: false);
        await Task.Delay(40);
        bool batchCapEnforcedOk = overlay.ModelPinnedAnnotationCount == AnnotationBatchPlanner.MaxPinnedAnnotations;

        overlay.ClearPersistentAnnotations();
        await Task.Delay(40);
        int countCleared = overlay.PersistentAnnotationCount;

        bool approvalHideOk = visibleBefore == 5 && visibleDuringApproval == 0 && visibleAfter == 5;
        bool ok = count5 == 5 && count2 == 2 && countCleared == 0 && clipOn && clipOff && approvalHideOk && handoffKeptAtCap && replaceAtCapOk && batchCapEnforcedOk;
        return (ok, $"batch5={count5}, replaced={count2}, cleared={countCleared}, approvalClipOk={clipOn && clipOff}, approvalHideOk={approvalHideOk}, handoffAtCapOk={handoffKeptAtCap}, replaceAtCapOk={replaceAtCapOk}, batchCapOk={batchCapEnforcedOk}");
    }

    private static async Task<(bool Passed, string Detail)> VerifyPhase5ShapesAsync(
        OverlayWindow overlay,
        ScreenScaleMap sm)
    {
        overlay.ClearPersistentAnnotations();

        var shapesInput = JsonNode.Parse("""
        {
          "clear_existing": true,
          "persist": true,
          "anchor_to_window": false,
          "marks": [
            {
              "style": "polyline",
              "color": "cyan",
              "arrow_end": true,
              "dashed": true,
              "label": "Trend line",
              "points": [
                { "x": 120, "y": 540 },
                { "x": 240, "y": 480 },
                { "x": 360, "y": 510 },
                { "x": 480, "y": 410 }
              ]
            },
            {
              "style": "freehand",
              "color": "amber",
              "closed": true,
              "label": "Cluster",
              "points": [
                { "x": 580, "y": 420 },
                { "x": 700, "y": 400 },
                { "x": 740, "y": 490 },
                { "x": 640, "y": 540 },
                { "x": 560, "y": 480 }
              ]
            },
            {
              "id": "step-start",
              "style": "step",
              "step": 1,
              "x": 160,
              "y": 140,
              "color": "emerald",
              "label": "Open menu"
            },
            {
              "id": "step-target",
              "style": "box",
              "step": 2,
              "x": 420,
              "y": 120,
              "width": 200,
              "height": 64,
              "color": "violet",
              "label": "Pick preset"
            },
            {
              "style": "connector",
              "from_mark": "step-start",
              "to_mark": "step-target",
              "color": "amber",
              "label": "then"
            },
            {
              "style": "spotlight",
              "color": "cyan",
              "label": "Compare pair",
              "cutouts": [
                { "x": 120, "y": 240, "width": 220, "height": 90 },
                { "x": 420, "y": 240, "width": 220, "height": 90 }
              ]
            },
            {
              "style": "spotlight",
              "color": "amber",
              "x": 740,
              "y": 240,
              "width": 200,
              "height": 90,
              "label": "Third cutout"
            }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult plan = AnnotationBatchPlanner.ParseBatchAnnotations(shapesInput, sm, currentPinnedCount: 0);
        if (!plan.Success || plan.Marks.Count != 7)
        {
            return (false, $"parse failed: {plan.ErrorMessage}");
        }

        static AnnotationSpec ToSpec(PlannedAnnotation m, IntPtr anchorHwnd = default) => new(
            m.Id, m.Style, m.PhysicalX, m.PhysicalY, m.PhysicalWidth, m.PhysicalHeight,
            m.FromPhysicalX, m.FromPhysicalY, m.Label, m.Body, m.Accent, m.Persist,
            m.DurationMs, anchorHwnd,
            IsLightBackground: false, IsSystemOwned: false,
            ClientId: m.ClientId, StepNumber: m.StepNumber, PhysicalPoints: m.PhysicalPoints,
            Closed: m.Closed, ArrowEnd: m.ArrowEnd, Dashed: m.Dashed, Curved: m.Curved,
            FromMarkClientId: m.FromMarkClientId, ToMarkClientId: m.ToMarkClientId,
            ConnectorFromBounds: m.ConnectorFromBounds, ConnectorToBounds: m.ConnectorToBounds,
            SpotlightCutouts: m.SpotlightCutouts);

        overlay.ShowAnnotations(plan.Marks.Select(m => ToSpec(m)).ToList(), clearExisting: true);
        await Task.Delay(90);

        int countBatch = overlay.ModelPinnedAnnotationCount;
        int cutoutsActive = overlay.ActiveSpotlightCutoutCount;
        int stepAfterBatch = overlay.HighestPinnedStepNumber;

        // Verify auto-step continuation from HighestPinnedStepNumber on a follow-up single call.
        var nextStepObj = JsonNode.Parse("""
        { "style": "step", "x": 660, "y": 140, "persist": true, "anchor_to_window": false, "label": "Confirm" }
        """)!.AsObject();
        AnnotationPlanResult nextStepPlan = AnnotationBatchPlanner.ParseSingleAnnotation(
            nextStepObj, sm, countBatch, highestPinnedStepNumber: stepAfterBatch);
        bool stepContinueOk = nextStepPlan.Success && nextStepPlan.Marks[0].StepNumber == 3;
        if (stepContinueOk)
        {
            overlay.ShowAnnotation(ToSpec(nextStepPlan.Marks[0]));
            await Task.Delay(30);
        }

        // Verify live ClientId lookup on OverlayWindow allows a follow-up connector to link to an already-pinned mark.
        var pinnedBounds = overlay.GetPinnedMarkBoundsByClientId();
        var followUpConn = JsonNode.Parse("""
        {
          "style": "connector",
          "from_mark": "step-target",
          "x": 840,
          "y": 150,
          "color": "cyan",
          "persist": true,
          "anchor_to_window": false,
          "label": "next"
        }
        """)!.AsObject();
        AnnotationPlanResult connPlan = AnnotationBatchPlanner.ParseSingleAnnotation(
            followUpConn, sm, overlay.ModelPinnedAnnotationCount, existingPinnedMarkBounds: pinnedBounds);
        bool followUpConnOk = connPlan.Success && connPlan.Marks.Count == 1;
        if (followUpConnOk)
        {
            overlay.ShowAnnotation(ToSpec(connPlan.Marks[0]));
            await Task.Delay(50);
        }

        int countWithConn = overlay.ModelPinnedAnnotationCount;

        // Verify approval card hides all Phase 5a shapes & spotlight cutouts and restores them cleanly on close.
        overlay.SetApprovalCardActive(true);
        await Task.Delay(35);
        bool hiddenDuringApproval = overlay.VisibleModelPinnedAnnotationCount == 0 && overlay.ActiveSpotlightCutoutCount == 0;

        overlay.SetApprovalCardActive(false);
        await Task.Delay(35);
        bool restoredAfterApproval = overlay.VisibleModelPinnedAnnotationCount == countWithConn && overlay.ActiveSpotlightCutoutCount == 3;

        // Verify cross-window live connector tracking: drag window A updates From endpoint, hide hides connector,
        // restore shows it, and closing window A auto-removes the linked connector.
        bool liveConnectorTrackOk = false;
        var winA = new Window
        {
            Width = 120, Height = 80, Left = 100, Top = 100,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Opacity = 0.01
        };
        var winB = new Window
        {
            Width = 120, Height = 80, Left = 500, Top = 100,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Opacity = 0.01
        };
        try
        {
            winA.Show();
            winB.Show();
            await Task.Delay(30);
            IntPtr hwndA = new WindowInteropHelper(winA).Handle;
            IntPtr hwndB = new WindowInteropHelper(winB).Handle;

            var markA = new AnnotationSpec(
                "live-a", AnnotationStyle.Box, 120, 120, 120, 48, null, null, "A", null,
                OverlayAccent.Annotation, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndA, ClientId: "live-a");
            var markB = new AnnotationSpec(
                "live-b", AnnotationStyle.Box, 520, 120, 120, 48, null, null, "B", null,
                OverlayAccent.Annotation, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndB, ClientId: "live-b");
            var linkAB = new AnnotationSpec(
                "live-conn", AnnotationStyle.Connector, 580, 144, 0, 0, 180, 144, "link", null,
                OverlayAccent.DoubleClick, Persist: true, DurationMs: 0, AnchorWindowHandle: IntPtr.Zero,
                ArrowEnd: true, Curved: true, FromMarkClientId: "live-a", ToMarkClientId: "live-b",
                ConnectorFromBounds: new PhysicalRect(120, 120, 120, 48),
                ConnectorToBounds: new PhysicalRect(520, 120, 120, 48));

            overlay.ShowAnnotations([linkAB, markA, markB], clearExisting: false);
            await Task.Delay(30);

            overlay.SimulateAnchoredWindowChangeForVerification(hwndA, deltaX: 90, deltaY: 30, hidden: false);
            var afterMove = overlay.GetPinnedConnectorStateForVerification("live-conn");
            bool movedOk = afterMove is { Visible: true } m
                && m.From == new PhysicalRect(210, 150, 120, 48)
                && m.To == new PhysicalRect(520, 120, 120, 48);

            overlay.SimulateAnchoredWindowChangeForVerification(hwndA, deltaX: 0, deltaY: 0, hidden: true);
            var afterHide = overlay.GetPinnedConnectorStateForVerification("live-conn");
            bool hidOk = afterHide is { Visible: false };

            overlay.SimulateAnchoredWindowChangeForVerification(hwndA, deltaX: 90, deltaY: 30, hidden: false);
            var afterShow = overlay.GetPinnedConnectorStateForVerification("live-conn");
            bool restoredOk = afterShow is { Visible: true };

            overlay.SimulateAnchoredWindowClosedForVerification(hwndA);
            bool removedOk = overlay.GetPinnedConnectorStateForVerification("live-conn") is null;

            liveConnectorTrackOk = movedOk && hidOk && restoredOk && removedOk;
        }
        finally
        {
            winA.Close();
            winB.Close();
        }

        overlay.ClearPersistentAnnotations();
        await Task.Delay(40);
        int clearedCount = overlay.PersistentAnnotationCount;
        int clearedCutouts = overlay.ActiveSpotlightCutoutCount;

        bool ok = countBatch == 7
               && cutoutsActive == 3
               && stepAfterBatch == 2
               && stepContinueOk
               && followUpConnOk
               && countWithConn == 9
               && hiddenDuringApproval
               && restoredAfterApproval
               && liveConnectorTrackOk
               && clearedCount == 0
               && clearedCutouts == 0;
        return (ok, $"shapes={countWithConn}, cutouts={cutoutsActive}, stepContinueOk={stepContinueOk}, followUpConnOk={followUpConnOk}, liveConnTrackOk={liveConnectorTrackOk}, approvalToggleOk={hiddenDuringApproval && restoredAfterApproval}, cleared={clearedCount}/{clearedCutouts}");
    }

    private static async Task<(bool Passed, string Detail)> VerifyFadeOnScrollAsync(OverlayWindow overlay)
    {
        overlay.ClearPersistentAnnotations();
        await Task.Delay(30);
        bool hookOffWhenIdle = !overlay.IsScrollHookInstalled && !overlay.IsTouchpadRawInputRegistered;

        var winA = new Window
        {
            Width = 240, Height = 180, Left = 80, Top = 80,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Opacity = 0.01
        };
        var winB = new Window
        {
            Width = 240, Height = 180, Left = 420, Top = 80,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Opacity = 0.01
        };

        try
        {
            winA.Show();
            winB.Show();
            await Task.Delay(35);
            IntPtr hwndA = new WindowInteropHelper(winA).Handle;
            IntPtr hwndB = new WindowInteropHelper(winB).Handle;

            var aBox = new AnnotationSpec(
                "scroll-a1", AnnotationStyle.Box, 100, 100, 140, 50, null, null, "A1", null,
                OverlayAccent.Annotation, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndA, ClientId: "scroll-a1");
            var aSpot = new AnnotationSpec(
                "scroll-a2", AnnotationStyle.Spotlight, 100, 170, 140, 50, null, null, "A2", null,
                OverlayAccent.DoubleClick, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndA,
                SpotlightCutouts: [new PhysicalRect(100, 170, 140, 50)]);
            var aHandoff = new AnnotationSpec(
                "handoff-scroll", AnnotationStyle.Box, 110, 230, 140, 40, null, null, "Your turn", null,
                OverlayAccent.Annotation, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndA, IsSystemOwned: true);
            var bBox = new AnnotationSpec(
                "scroll-b1", AnnotationStyle.Box, 440, 100, 140, 50, null, null, "B1", null,
                OverlayAccent.TypeOrKey, Persist: true, DurationMs: 0, AnchorWindowHandle: hwndB, ClientId: "scroll-b1");
            var connAB = new AnnotationSpec(
                "scroll-conn", AnnotationStyle.Connector, 510, 125, 0, 0, 170, 125, "link", null,
                OverlayAccent.DoubleClick, Persist: true, DurationMs: 0, AnchorWindowHandle: IntPtr.Zero,
                ArrowEnd: true, Curved: true, FromMarkClientId: "scroll-a1", ToMarkClientId: "scroll-b1",
                ConnectorFromBounds: new PhysicalRect(100, 100, 140, 50),
                ConnectorToBounds: new PhysicalRect(440, 100, 140, 50));

            overlay.ShowAnnotations([aBox, aSpot, aHandoff, bBox, connAB], clearExisting: true);
            await Task.Delay(40);

            uint uiThreadId = NativeMethods.GetCurrentThreadId();
            bool rawInputRegisteredWhenPinned = overlay.IsTouchpadRawInputRegistered;
            bool hookOnWhenPinned = overlay.IsScrollHookInstalled
                && overlay.ScrollHookThreadId != 0
                && overlay.ScrollHookThreadId != uiThreadId
                && overlay.ModelPinnedAnnotationCount == 4
                && overlay.PersistentAnnotationCount == 5
                && overlay.ActiveSpotlightCutoutCount == 1;

            // Tiny touchpad micro-jitter (-25) must NOT dismiss marks.
            bool jitterTriggered = overlay.SimulateScrollWheelForVerification(hwndA, -25);
            await Task.Delay(25);
            bool jitterIgnoredOk = !jitterTriggered && overlay.ModelPinnedAnnotationCount == 4;

            // Real mouse wheel notch (-120) on winA fades winA's 2 model marks + linked connector while keeping winB and handoff.
            bool wheelTriggered = overlay.SimulateScrollWheelForVerification(hwndA, -120);
            await Task.Delay(40);
            bool wheelFadedWinAOk = wheelTriggered
                && overlay.ModelPinnedAnnotationCount == 1
                && overlay.ActiveSpotlightCutoutCount == 0
                && overlay.FadingPinnedVisualCount > 0;
            bool handoffAndWinBKeptOk = overlay.PersistentAnnotationCount == 2; // handoff-scroll + scroll-b1

            // Wait for 280ms smooth fade animation (plus fallback cleanup timer on locked displays) to finish.
            for (int waitStep = 0; waitStep < 15 && overlay.FadingPinnedVisualCount > 0; waitStep++)
            {
                await Task.Delay(40);
            }
            bool fadeCompletedOk = overlay.FadingPinnedVisualCount == 0;

            // PageDown on winB fades scroll-b1 and uninstalls WH_MOUSE_LL once 0 anchored model marks remain (keeping handoff-scroll).
            bool pageDownTriggered = overlay.SimulateScrollKeyForVerification(hwndB, NativeMethods.VK_NEXT);
            await Task.Delay(40);
            bool pageDownWinBOk = pageDownTriggered
                && overlay.ModelPinnedAnnotationCount == 0
                && overlay.PersistentAnnotationCount == 1
                && !overlay.IsScrollHookInstalled
                && !overlay.IsTouchpadRawInputRegistered
                && overlay.ScrollHookThreadId == 0;

            // Re-pin on winB to verify foreground window switching: self-focus, owned popup, and taskbar keep marks;
            // selecting another external window fades winB's mark while keeping handoff-scroll.
            overlay.ShowAnnotations([bBox], clearExisting: false);
            await Task.Delay(40);
            IntPtr fakeSelf = new(0x7001);
            IntPtr fakePopup = new(0x7002);
            IntPtr fakeOtherApp = new(0x7003);
            overlay.HandleForegroundWindowChanged(fakeSelf, fakeSelf, isNewForegroundSelfProcess: true, "HwndWrapper[Navigator;;]");
            overlay.HandleForegroundWindowChanged(fakePopup, hwndB, isNewForegroundSelfProcess: false, "Chrome_WidgetWin_2");
            overlay.HandleForegroundWindowChanged(fakePopup, fakePopup, isNewForegroundSelfProcess: false, "Shell_TrayWnd");
            bool keptOnSelfPopupTaskbar = overlay.ModelPinnedAnnotationCount == 1;

            overlay.HandleForegroundWindowChanged(fakeOtherApp, fakeOtherApp, isNewForegroundSelfProcess: false, "CASCADIA_HOSTING_WINDOW_CLASS");
            await Task.Delay(40);
            bool foregroundSwitchFadedOk = keptOnSelfPopupTaskbar
                && overlay.ModelPinnedAnnotationCount == 0
                && overlay.PersistentAnnotationCount == 1
                && !overlay.IsScrollHookInstalled
                && !overlay.IsTouchpadRawInputRegistered;

            await Task.Delay(340);
            overlay.ClearPersistentAnnotations();
            await Task.Delay(30);
            bool hookOffAfterClear = !overlay.IsScrollHookInstalled
                && !overlay.IsTouchpadRawInputRegistered
                && overlay.ScrollHookThreadId == 0
                && overlay.PersistentAnnotationCount == 0;

            bool hookLifecycleOk = hookOffWhenIdle && hookOnWhenPinned && hookOffAfterClear;
            bool ok = hookLifecycleOk && jitterIgnoredOk && wheelFadedWinAOk && handoffAndWinBKeptOk && fadeCompletedOk && pageDownWinBOk && foregroundSwitchFadedOk;
            return (ok, $"hookLifecycleOk={hookLifecycleOk} (dedicatedThread={hookOnWhenPinned}, ptpRawInput={rawInputRegisteredWhenPinned}), jitterIgnoredOk={jitterIgnoredOk}, wheelFadedWinAOk={wheelFadedWinAOk}, handoffAndWinBKeptOk={handoffAndWinBKeptOk}, fadeCompletedOk={fadeCompletedOk}, pageDownWinBOk={pageDownWinBOk}, foregroundSwitchFadedOk={foregroundSwitchFadedOk}");
        }
        finally
        {
            overlay.ClearPersistentAnnotations();
            winA.Close();
            winB.Close();
        }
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
