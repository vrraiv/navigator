using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase4Tests
{
    [Theory]
    [InlineData("Hybrid Viz 01!", "hybrid-viz-01")]
    [InlineData("  My_Chart  ", "my_chart")]
    [InlineData("a/b/c?x=1", "a-b-c-x-1")]
    public void ArtifactHtmlSandbox_NormalizesSlugIds(string raw, string expected)
    {
        Assert.Equal(expected, ArtifactHtmlSandbox.NormalizeId(raw));
    }

    [Fact]
    public void ArtifactHtmlSandbox_SanitizesTitlesAndStripsControlChars()
    {
        string dirty = "Hybrid\nArgument\tExplorer\x00   With   Extra Spaces And A Very Long Suffix That Exceeds Sixty Characters Easily";
        string clean = ArtifactHtmlSandbox.SanitizeTitle(dirty);

        Assert.DoesNotContain("\n", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("\t", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", clean, StringComparison.Ordinal);
        Assert.True(clean.Length <= 60);
        Assert.StartsWith("Hybrid Argument Explorer", clean);
    }

    [Fact]
    public void ArtifactHtmlSandbox_Enforces32KbPayloadLimit()
    {
        Assert.False(ArtifactHtmlSandbox.ValidateHtmlPayload("").Valid);
        Assert.True(ArtifactHtmlSandbox.ValidateHtmlPayload("<div>ok</div>").Valid);

        string oversized = new('a', ArtifactHtmlSandbox.MaxHtmlBytes + 100);
        var (valid, err) = ArtifactHtmlSandbox.ValidateHtmlPayload(oversized);
        Assert.False(valid);
        Assert.Contains("too large", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArtifactHtmlSandbox_WrapsInSandboxedIframeWithoutModalsOrSameOrigin()
    {
        string shell = ArtifactHtmlSandbox.BuildOuterShellHtml("<div><script>alert('hi')</script></div>");

        Assert.Contains("sandbox=\"allow-scripts\"", shell);
        Assert.DoesNotContain("allow-modals", shell);
        Assert.DoesNotContain("allow-popups", shell);
        Assert.DoesNotContain("allow-same-origin", shell);
        Assert.DoesNotContain("allow-top-navigation", shell);
        Assert.Contains("default-src 'none'", shell);
        Assert.Contains("connect-src 'none'", shell);
        Assert.Contains("base-uri 'none'", shell);
        Assert.Contains("webrtc 'block'", shell);
        Assert.DoesNotContain("frame-src 'self' about: data:", shell);
        Assert.Contains("color-scheme: dark", shell);
        Assert.Contains("RTCPeerConnection", shell);
        Assert.Contains("securitypolicyviolation", shell);
        Assert.Contains("__navGuardInstalled", ArtifactHtmlSandbox.DocumentCreatedGuardScript);
    }

    [Theory]
    [InlineData("about:blank", true)]
    [InlineData("about:srcdoc", true)]
    [InlineData("data:text/html,<h1>hi</h1>", false)]
    [InlineData("https://evil.example.com", false)]
    [InlineData("http://127.0.0.1:8080", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("javascript:alert(1)", false)]
    public void ArtifactHtmlSandbox_NavigationFilterBlocksExternalSchemes(string uri, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, ArtifactHtmlSandbox.IsAllowedNavigationUri(uri));
    }

    [Theory]
    [InlineData("about:blank", true)]
    [InlineData("data:image/png;base64,AAAA", true)]
    [InlineData("blob:null/1234", true)]
    [InlineData("https://cdn.jsdelivr.net/npm/chart.js", false)]
    [InlineData("ws://localhost:1234", false)]
    [InlineData("file:///C:/Users/secret.txt", false)]
    public void ArtifactHtmlSandbox_ResourceFilterBlocksNetworkAndFiles(string uri, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, ArtifactHtmlSandbox.IsAllowedResourceUri(uri));
    }

    [Fact]
    public void ArtifactHtmlSandbox_ExplicitRightMarginPlacementStaysInMarginAndClearsDismissBar()
    {
        // Explicit right-margin request (e.g. beside a PDF column) must NOT be shoved left onto text for a closed approval card.
        var (left, top, w, h) = ArtifactHtmlSandbox.ComputeSafePlacement(
            workLeft: 0,
            workTop: 0,
            workWidth: 1920,
            workHeight: 1040,
            requestedLeftDip: 1500,
            requestedTopDip: 120,
            requestedWidthDip: 380,
            requestedHeightDip: 620);

        Assert.Equal(1500, left);
        Assert.Equal(120, top);
        Assert.Equal(380, w);
        Assert.Equal(620, h);
        Assert.True(left + w <= 1920);
        Assert.True(top + h <= 1040 - ArtifactHtmlSandbox.ExplicitBottomSafeReserveDip + 1);

        // Out-of-bounds explicit coordinates still clamp safely inside work area and clear the bottom dismiss strip.
        var (clampedLeft, clampedTop, cw, ch) = ArtifactHtmlSandbox.ComputeSafePlacement(
            workLeft: 0,
            workTop: 0,
            workWidth: 1920,
            workHeight: 1040,
            requestedLeftDip: 1850,
            requestedTopDip: 960,
            requestedWidthDip: 420,
            requestedHeightDip: 400);

        Assert.True(clampedLeft + cw <= 1920);
        Assert.True(clampedTop + ch <= 1040 - ArtifactHtmlSandbox.ExplicitBottomSafeReserveDip + 1);
    }

    [Fact]
    public void ArtifactHtmlSandbox_LightThemeAndTransparentCanvasEmitPaperInkStyles()
    {
        string lightShell = ArtifactHtmlSandbox.BuildOuterShellHtml(
            "<p>Paper note</p>",
            includeVendorAssets: true,
            isLightTheme: true,
            transparentBackground: true);

        Assert.Contains("data-theme=\"light\"", lightShell);
        Assert.Contains("color-scheme: light", lightShell);
        Assert.Contains("background: transparent", lightShell);
        Assert.Contains("allowtransparency=\"true\"", lightShell);
        Assert.Contains("#0F172A", lightShell);
        Assert.Equal(ArtifactAppearance.Margin, ArtifactHtmlSandbox.ParseAppearance(null));
        Assert.Equal(ArtifactAppearance.Floating, ArtifactHtmlSandbox.ParseAppearance("floating"));
        Assert.Equal(ArtifactAppearance.Window, ArtifactHtmlSandbox.ParseAppearance("window"));
        Assert.True(ArtifactHtmlSandbox.ResolveIsLightTheme(ArtifactTheme.Auto, sampledLightBackground: true));
        Assert.False(ArtifactHtmlSandbox.ResolveIsLightTheme(ArtifactTheme.Dark, sampledLightBackground: true));
    }

    [Fact]
    public void ScreenCaptureService_SampleRegionBackgroundDetectsWhitePaperWithTextAndDarkApps()
    {
        const int w = 120;
        const int h = 80;

        // White paper (#FFFFFF) with ~15% dark text strokes -> median must stay white & light!
        byte[] paper = new byte[w * h * 4];
        for (int i = 0; i < paper.Length; i += 4)
        {
            paper[i] = 0xFA;     // B
            paper[i + 1] = 0xFC; // G
            paper[i + 2] = 0xFF; // R
            paper[i + 3] = 0xFF;
        }
        for (int y = 10; y < 70; y += 8)
        {
            for (int x = 10; x < 110; x++)
            {
                int idx = (y * w + x) * 4;
                paper[idx] = 0x10;
                paper[idx + 1] = 0x10;
                paper[idx + 2] = 0x10;
            }
        }

        var lightSample = ScreenCaptureService.SampleRegionBackground(paper, w, h, 0, 0, w, h);
        Assert.True(lightSample.IsLight);
        Assert.True(lightSample.R >= 245 && lightSample.G >= 245 && lightSample.B >= 245);

        // Dark IDE (#181C28)
        byte[] dark = new byte[w * h * 4];
        for (int i = 0; i < dark.Length; i += 4)
        {
            dark[i] = 0x28;
            dark[i + 1] = 0x1C;
            dark[i + 2] = 0x18;
            dark[i + 3] = 0xFF;
        }

        var darkSample = ScreenCaptureService.SampleRegionBackground(dark, w, h, 0, 0, w, h);
        Assert.False(darkSample.IsLight);
        Assert.Equal(0x18, darkSample.R);
    }

    [Fact]
    public void MarginAnnotationsAndToggleHotkeyFallbacks_ParseCleanly()
    {
        Assert.Equal(AnnotationStyle.MarginNote, AgentController.ParseAnnotationStyle("margin_note", hasSize: false, hasBody: true));
        Assert.Equal(AnnotationStyle.Underline, AgentController.ParseAnnotationStyle("underline", hasSize: true, hasBody: false));
        Assert.Equal(AnnotationStyle.Bracket, AgentController.ParseAnnotationStyle("bracket", hasSize: true, hasBody: true));

        var candidates = TrayIconService.GetToggleHotkeyCandidates("Ctrl+Alt+Space");
        Assert.Equal("Ctrl+Alt+Space", candidates[0]);
        Assert.Contains("Ctrl+Alt+N", candidates);
        Assert.True(candidates.Count >= 4);

        // Configured hotkey already in fallbacks should not be duplicated.
        var deduped = TrayIconService.GetToggleHotkeyCandidates("Ctrl+Alt+N");
        Assert.Equal("Ctrl+Alt+N", deduped[0]);
        Assert.Equal(deduped.Count, deduped.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ClaudeAgentClient_SystemPromptAndToolResultsWarnAboutCaptureExclusion()
    {
        var sys = ClaudeAgentClient.BuildCachedSystemBlocks(1408, 792, includeInteractiveArtifactTools: true);
        string sysText = sys[0]!["text"]!.GetValue<string>();
        Assert.Contains("excluded from screen captures", sysText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NEVER call `screenshot`", sysText, StringComparison.OrdinalIgnoreCase);

        var tools = ClaudeAgentClient.BuildCachedToolsArray(1408, 792, includeInteractiveArtifactTools: true);
        var renderTool = tools.First(t => t?["name"]?.GetValue<string>() == "render_artifact")!.AsObject();
        var props = renderTool["input_schema"]!["properties"]!.AsObject();
        Assert.NotNull(props["appearance"]);
        Assert.NotNull(props["theme"]);
        Assert.Contains("capture-excluded", renderTool["description"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        var drawTool = tools.First(t => t?["name"]?.GetValue<string>() == "draw_annotation")!.AsObject();
        string styleEnum = drawTool["input_schema"]!["properties"]!["style"]!["enum"]!.ToJsonString();
        Assert.Contains("margin_note", styleEnum);
        Assert.Contains("underline", styleEnum);
        Assert.Contains("bracket", styleEnum);
        Assert.Contains("do not mention screenshot exclusion", sysText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ShellHost", true)]
    [InlineData("ShellExperienceHost", true)]
    [InlineData("SearchHost", true)]
    [InlineData("TextInputHost", true)]
    [InlineData("Acrobat", false)]
    [InlineData("chrome", false)]
    [InlineData("Code", false)]
    public void AgentController_IdentifiesTransientWindowsShellProcesses(string processName, bool expectedTransient)
    {
        Assert.Equal(expectedTransient, AgentController.IsTransientWindowsShellProcess(processName));
    }

    [Fact]
    public void VoiceService_SilenceFloorRejectsRoomNoiseTapAndAcceptsSpeech()
    {
        // -52.7 dBFS peak (~0.0023 linear) should be rejected as ambient noise
        Assert.False(VoiceService.IsAboveSpeechSilenceFloor(0.0023f));
        Assert.False(VoiceService.IsAboveSpeechSilenceFloor(0.0040f));
        // Real speech peak (~-28 dBFS = 0.04 linear) passes cleanly
        Assert.True(VoiceService.IsAboveSpeechSilenceFloor(0.04f));
    }

    [Fact]
    public async Task ClaudeAgentClient_RetriesOnceOnTransientHttpRequestException()
    {
        int calls = 0;
        var handler = new TransientFailOnceHandler(() =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpRequestException("No such host is known. (api.anthropic.com:443)");
            }

            return """
            {
              "id": "msg_retry_ok",
              "type": "message",
              "role": "assistant",
              "stop_reason": "end_turn",
              "content": [{ "type": "text", "text": "Recovered after DNS blip." }],
              "usage": { "input_tokens": 100, "output_tokens": 10 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var history = new List<JsonObject>
        {
            new()
            {
                ["role"] = "user",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "ping" } }
            }
        };

        var res = await client.SendTurnAsync("sk-ant-test", "claude-haiku-5-5", history, 1408, 792, "low", CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Single(res.TextBlocks);
        Assert.Equal("Recovered after DNS blip.", res.TextBlocks[0]);
    }

    private sealed class TransientFailOnceHandler : HttpMessageHandler
    {
        private readonly Func<string> _responder;
        public TransientFailOnceHandler(Func<string> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = _responder();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void ArtifactHtmlSandbox_DefaultPlacementCascadesWithoutOverlappingApprovalZone()
    {
        var p0 = ArtifactHtmlSandbox.ComputeSafePlacement(0, 0, 1920, 1040, null, null, 480, 440, existingWidgetCount: 0);
        var p1 = ArtifactHtmlSandbox.ComputeSafePlacement(0, 0, 1920, 1040, null, null, 480, 440, existingWidgetCount: 1);
        var p2 = ArtifactHtmlSandbox.ComputeSafePlacement(0, 0, 1920, 1040, null, null, 480, 440, existingWidgetCount: 2);

        Assert.NotEqual((p0.Left, p0.Top), (p1.Left, p1.Top));
        Assert.NotEqual((p1.Left, p1.Top), (p2.Left, p2.Top));
        foreach (var p in new[] { p0, p1, p2 })
        {
            bool overlapsApproval = p.Left + p.Width > (1920 - ArtifactHtmlSandbox.ApprovalSafeWidthDip)
                                 && p.Top + p.Height > (1040 - ArtifactHtmlSandbox.ApprovalSafeHeightDip);
            Assert.False(overlapsApproval);
        }
    }

    [Fact]
    public void ClaudeAgentClient_ConditionallyAdvertisesArtifactToolsAndClearsToolInputs()
    {
        var toolsWith = ClaudeAgentClient.BuildCachedToolsArray(1408, 792, includeInteractiveArtifactTools: true);
        var toolsWithout = ClaudeAgentClient.BuildCachedToolsArray(1408, 792, includeInteractiveArtifactTools: false);

        Assert.Equal(24, toolsWith.Count);
        Assert.Equal(22, toolsWithout.Count);
        Assert.Contains(toolsWith, t => t?["name"]?.GetValue<string>() == "render_artifact");
        Assert.Contains(toolsWith, t => t?["name"]?.GetValue<string>() == "close_artifacts");
        Assert.Contains(toolsWith, t => t?["name"]?.GetValue<string>() == "watch_screen");
        Assert.Contains(toolsWith, t => t?["name"]?.GetValue<string>() == "stop_watchers");
        Assert.DoesNotContain(toolsWithout, t => t?["name"]?.GetValue<string>() == "render_artifact");

        var ctx = ClaudeAgentClient.BuildContextManagementConfig();
        Assert.True(ctx["edits"]?[0]?["clear_tool_inputs"]?.GetValue<bool>());
    }

    [Fact]
    public async Task AgentController_RenderArtifactAndCloseArtifacts_ReturnModelRectAndReportRuntimeErrors()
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
                  "id": "msg_art_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    {
                      "type": "tool_use",
                      "id": "t_art_1",
                      "name": "render_artifact",
                      "input": {
                        "id": "hybrid-eq",
                        "title": "Hybrid Inequality Explorer",
                        "html": "<div><input type='range' /></div>",
                        "width": 500,
                        "height": 400
                      }
                    }
                  ],
                  "usage": { "input_tokens": 600, "output_tokens": 90 }
                }
                """;
            }

            if (callNum == 2)
            {
                return """
                {
                  "id": "msg_art_2",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    {
                      "type": "tool_use",
                      "id": "t_art_2",
                      "name": "close_artifacts",
                      "input": { "id": "hybrid-eq" }
                    }
                  ],
                  "usage": { "input_tokens": 620, "output_tokens": 30 }
                }
                """;
            }

            return """
            {
              "id": "msg_art_3",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Rendered and closed the interactive widget." } }
              ],
              "usage": { "input_tokens": 640, "output_tokens": 25 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var artifactSpy = new FakeArtifactPresenter(runtimeAvailable: true, nextErrors: ["Blocked by sandbox CSP (script-src): https://cdn.example.com"]);
        var activities = new List<string>();

        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new Phase4FakeCapture(),
            new Phase4FakeUia(),
            new InputService(),
            new Phase4FakeOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            artifactPresenter: artifactSpy);

        controller.ActivityMessage += activities.Add;

        await controller.RunAsync("Make an interactive hybrid visualization", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Single(artifactSpy.RenderedRequests);
        Assert.Equal("hybrid-eq", artifactSpy.RenderedRequests[0].Id);
        Assert.Equal(1, artifactSpy.CloseCalls);

        // Turn 1 advertised 24 tools because artifact runtime is available
        Assert.Equal(24, capturedPayloads[0]["tools"]!.AsArray().Count);

        // Turn 2 reported the CSP error back as is_error=true (without embedding an image inside the error tool_result!)
        var turn2Content = capturedPayloads[1]["messages"]!.AsArray()[2]!["content"]!.AsArray();
        var tr = turn2Content[0]!.AsObject();
        Assert.True(tr["is_error"]?.GetValue<bool>());
        Assert.Contains("Untrusted widget console", tr["content"]!.ToJsonString());
        Assert.Contains("Blocked by sandbox CSP", tr["content"]!.ToJsonString());
        Assert.Contains(activities, a => a.Contains("Hybrid Inequality Explorer"));
    }

    [Fact]
    public async Task AgentController_OmitsArtifactToolsWhenWebView2Unavailable()
    {
        var capturedPayloads = new List<JsonObject>();
        var handler = new StubHttpHandler(reqBody =>
        {
            capturedPayloads.Add(JsonNode.Parse(reqBody)!.AsObject());
            return """
            {
              "id": "msg_no_wv2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Done." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new Phase4FakeCapture(),
            new Phase4FakeUia(),
            new InputService(),
            new Phase4FakeOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            artifactPresenter: new FakeArtifactPresenter(runtimeAvailable: false));

        await controller.RunAsync("Hello", dryRun: true, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(22, capturedPayloads[0]["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task AgentController_ClickPointAbortDisposesTemporaryWidgetEvasion()
    {
        int callNum = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callNum++;
            if (callNum == 1)
            {
                return """
                {
                  "id": "msg_evade_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    {
                      "type": "tool_use",
                      "id": "t_click_1",
                      "name": "click_point",
                      "input": { "x": 400, "y": 300, "label": "Target" }
                    }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 40 }
                }
                """;
            }

            return """
            {
              "id": "msg_evade_2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Done." } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var artifactSpy = new FakeArtifactPresenter(runtimeAvailable: true);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", EnableDriftGuard = true },
            new Phase4FakeCapture(forceDriftFail: true),
            new Phase4FakeUia(),
            new InputService(),
            new Phase4FakeOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            artifactPresenter: artifactSpy);

        await controller.RunAsync("Click target", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(1, artifactSpy.EvasionStartCount);
        Assert.Equal(1, artifactSpy.EvasionRestoreCount);
    }

    private sealed class FakeArtifactPresenter : IArtifactPresenter
    {
        private readonly IReadOnlyList<string> _errors;
        public bool IsRuntimeAvailable { get; }
        public int ActiveArtifactCount { get; private set; }
        public List<ArtifactRenderRequest> RenderedRequests { get; } = new();
        public int CloseCalls { get; private set; }
        public event Action<int>? ActiveArtifactCountChanged { add { } remove { } }

        public FakeArtifactPresenter(bool runtimeAvailable, IReadOnlyList<string>? nextErrors = null)
        {
            IsRuntimeAvailable = runtimeAvailable;
            _errors = nextErrors ?? Array.Empty<string>();
        }

        public Task<ArtifactRenderResult> RenderArtifactAsync(ArtifactRenderRequest request, CancellationToken ct)
        {
            RenderedRequests.Add(request);
            ActiveArtifactCount++;
            return Task.FromResult(new ArtifactRenderResult(
                true, request.Id, request.Title, 1100, 120, 640, 520, _errors));
        }

        public int CloseArtifacts(string? id = null)
        {
            CloseCalls++;
            int closed = ActiveArtifactCount;
            ActiveArtifactCount = 0;
            return closed;
        }

        public bool IsArtifactWindowHandle(IntPtr hwnd) => false;
        public int EvasionStartCount { get; private set; }
        public int EvasionRestoreCount { get; private set; }

        public Task<IAsyncDisposable?> TemporarilyHideForPointAsync(int physicalX, int physicalY)
        {
            EvasionStartCount++;
            return Task.FromResult<IAsyncDisposable?>(new RestoreTracker(() => EvasionRestoreCount++));
        }

        private sealed class RestoreTracker(Action onDispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                onDispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Phase4FakeOverlay : IOverlayPresenter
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

    private sealed class Phase4FakeCapture : IScreenCaptureService
    {
        private readonly bool _forceDriftFail;
        private readonly ScreenScaleMap _map = new(0, 0, 1920, 1080, 1408, 792);
        public Phase4FakeCapture(bool forceDriftFail = false) => _forceDriftFail = forceDriftFail;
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
            Task.FromResult(_forceDriftFail
                ? new DriftCheckResult(false, 0.35, 0.0, 160, 120, "Simulated drift")
                : new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));
        public NativeZoomCrop CaptureNativeZoomCrop(ScreenScaleMap scaleMap, double modelCenterX, double modelCenterY, int desiredPhysicalWidth = 640, int desiredPhysicalHeight = 400, byte[]? existingNativeBgra = null) =>
            new() { JpegBytes = [0xFF, 0xD8], Base64Jpeg = "/9g=", PhysicalLeft = 0, PhysicalTop = 0, PhysicalWidth = desiredPhysicalWidth, PhysicalHeight = desiredPhysicalHeight, ModelLeft = 0, ModelTop = 0, ModelRight = 200, ModelBottom = 150 };
        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));
        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) => Task.FromResult(0.0);
    }

    [Fact]
    public async Task ArtifactWidgetManager_WithoutGraphicsDevice_FailsCleanlyWithoutOpeningAWindow()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Dispatcher dispatcher = await ready.Task;

        try
        {
            ArtifactWidgetManager manager = await dispatcher.InvokeAsync(
                () => new ArtifactWidgetManager(dispatcher, canCreateGraphicsDevice: () => false));
            Assert.False(manager.IsDisplayAvailable);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ArtifactRenderResult result = await manager.RenderArtifactAsync(
                new ArtifactRenderRequest("no-display", "No Display", "<div>hi</div>", null, null, 380, 280, IntPtr.Zero),
                cts.Token);

            Assert.False(result.Success);
            Assert.Equal(0, manager.ActiveArtifactCount);
            if (manager.IsRuntimeAvailable)
            {
                Assert.Contains("active display", result.ErrorMessage);
            }

            await dispatcher.InvokeAsync(manager.Dispose);
        }
        finally
        {
            dispatcher.InvokeShutdown();
        }
    }

    private sealed class Phase4FakeUia : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "chrome", WindowTitle = "Crypto-Notes", Elements = [] });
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
