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

public sealed class PrepAndPhase1Tests
{
    [Fact]
    public void Pricing_Haiku55_IsTenTimesLowerThanHaiku45()
    {
        var haiku55 = new AppSettings { Model = "claude-haiku-5-5" };
        var haiku45 = new AppSettings { Model = "claude-haiku-4-5" };

        double cost55 = haiku55.EstimateCostUsd(1_000_000, 1_000_000, 1_000_000, 1_000_000);
        double cost45 = haiku45.EstimateCostUsd(1_000_000, 1_000_000, 1_000_000, 1_000_000);

        Assert.Equal(0.10 + 0.50 + 0.125 + 0.01, cost55, precision: 6);
        Assert.Equal(1.00 + 5.00 + 1.25 + 0.10, cost45, precision: 6);
    }

    // This replaces a table for ScreenScaleMap.ComputeTargetDimensions, which the app no longer calls. The function
    // below is the one that sizes every screenshot sent to the model, and it had no unit test.
    [Theory]
    [InlineData(1280, 720)]    // already within budget: stays native
    [InlineData(600, 400)]     // small lasso crop: stays native
    [InlineData(1920, 1080)]   // 1080p
    [InlineData(2560, 1600)]   // 16:10 laptop
    [InlineData(3840, 2160)]   // 4K
    [InlineData(1004, 1873)]   // portrait
    [InlineData(5120, 1440)]   // ultrawide
    public void ScreenCapture_ModelImageStaysWithinTheSizeBudgetAndKeepsItsShape(int physW, int physH)
    {
        var (w, h) = ScreenCaptureService.ComputeOptimalModelDimensions(physW, physH);

        Assert.InRange(w, 64, ScreenCaptureService.MaxModelLongEdge);
        Assert.InRange(h, 64, ScreenCaptureService.MaxModelLongEdge);
        Assert.True((long)w * h <= ScreenCaptureService.MaxModelPixelArea, $"{w}x{h} exceeds the pixel budget.");
        Assert.True(w <= physW && h <= physH, "The image must never be scaled up.");
        Assert.InRange(((double)w / h) / ((double)physW / physH), 0.98, 1.02);

        bool fitsNatively = physW <= ScreenCaptureService.MaxModelLongEdge
                         && physH <= ScreenCaptureService.MaxModelLongEdge
                         && (long)physW * physH <= ScreenCaptureService.MaxModelPixelArea;
        if (fitsNatively)
        {
            Assert.Equal((physW, physH), (w, h));
        }
    }

    [Fact]
    public void ScaleMap_4KAndLassoCrop_RoundTripCoordinatesAccurately()
    {
        var map4k = new ScreenScaleMap(0, 0, 3840, 2160, 1568, 882);
        var (px, py) = map4k.ModelToPhysical(784, 441);
        Assert.InRange(px, 1918, 1922);
        Assert.InRange(py, 1078, 1082);

        var crop = new ScreenScaleMap(500, 300, 800, 600, 800, 600);
        var (cpx, cpy) = crop.ModelToPhysical(100, 50);
        Assert.Equal(600, cpx);
        Assert.Equal(350, cpy);

        var (mx, my, mw, mh) = crop.PhysicalRectToModel(600, 350, 200, 100);
        Assert.Equal((100, 50, 200, 100), (mx, my, mw, mh));
    }

    [Fact]
    public void PixelDiffRatio_DetectsSmallChangesAndIdenticalFrames()
    {
        byte[] a = new byte[1000 * 4];
        byte[] b = new byte[1000 * 4];
        Assert.Equal(0.0, ScreenCaptureService.ComputePixelDiffRatio(a, b));

        // Flip 2 pixels above threshold -> 0.002 (0.2%)
        b[0] = 50;
        b[4] = 50;
        Assert.Equal(0.002, ScreenCaptureService.ComputePixelDiffRatio(a, b), precision: 6);

        // Mismatched sizes return 1.0
        Assert.Equal(1.0, ScreenCaptureService.ComputePixelDiffRatio(a, new byte[40]));
    }

    [Fact]
    public void FormatStdoutAndStderr_PreservesStderrBehindLargeStdout()
    {
        string hugeStdout = new string('A', 20000);
        string stderr = "Fatal error: file locked";

        string formatted = PowerShellSafety.FormatStdoutAndStderr(hugeStdout, stderr, maxTotalChars: 4000);

        Assert.Contains("STDERR:", formatted);
        Assert.Contains("Fatal error: file locked", formatted);
        Assert.Contains("[stdout truncated]", formatted);
        Assert.True(formatted.Length <= 4100);
    }

    [Fact]
    public void ValidateRecyclePath_RejectsSystemAppDataUncOversizedAndSensitivePaths()
    {
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"C:\").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"C:\Windows").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"C:\Windows\System32\cmd.exe").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"C:\Users\alice\.ssh\id_rsa").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"C:\projects\navigator\.env").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(@"\\fileserver\share\doc.txt").Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath("relative.txt").Allowed);

        // AppData / LocalApplicationData / ProgramData subtrees must be protected
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.False(PowerShellSafety.ValidateRecyclePath(appData).Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(Path.Combine(appData, "SomeApp")).Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(Path.Combine(localAppData, "SomeApp")).Allowed);
        Assert.False(PowerShellSafety.ValidateRecyclePath(Path.Combine(programData, "SomeApp")).Allowed);

        // Verify a normal file on fixed drive outside protected trees is allowed, and size cap works
        string safeDir = Path.Combine(@"C:\projects\navigator\SkydiveWin.Tests\bin", $"recycle_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(safeDir);
        string tempFile = Path.Combine(safeDir, "sample.txt");
        File.WriteAllText(tempFile, new string('x', 2048));
        try
        {
            Assert.True(PowerShellSafety.ValidateRecyclePath(tempFile).Allowed);
            Assert.False(PowerShellSafety.ValidateRecyclePath(tempFile, maxBytes: 1024).Allowed);
        }
        finally
        {
            Directory.Delete(safeDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Remove-Item C:\\temp\\foo.txt")]
    [InlineData("ls C:\\")] // alias rejected
    [InlineData("iex 'Get-Date'")] // Invoke-Expression alias
    [InlineData("Invoke-Expression 'Get-Date'")]
    [InlineData("& 'cmd.exe' /c dir")] // call operator
    [InlineData(". C:\\temp\\script.ps1")] // dot-source
    [InlineData("[System.IO.File]::ReadAllText('C:\\temp\\a.txt')")] // .NET type
    [InlineData("(Get-Item C:\\temp).Delete()")] // .NET method invocation
    [InlineData("Get-Date > C:\\temp\\out.txt")] // redirection
    [InlineData("Write-Output $env:ANTHROPIC_API_KEY")] // env access blocked
    [InlineData("Get-Content C:\\Users\\vrrai\\.ssh\\id_rsa")] // credential path
    [InlineData("Get-Content C:\\projects\\navigator\\.env")] // .env path
    [InlineData("Start-Process notepad")] // disallowed cmdlet
    [InlineData("Add-Type -AssemblyName Microsoft.VisualBasic")] // Add-Type blocked
    [InlineData("Get-ChildItem -Confirm:$false")] // -Confirm blocked
    [InlineData("Get-ChildItem $DesktopPath | ForEach-Object Delete")] // ForEach-Object bare member call
    [InlineData("Get-Process | ForEach-Object -MemberName Kill")] // ForEach-Object -MemberName
    [InlineData("Get-Item $DesktopPath | ForEach-Object { $_.Attributes = 'Hidden' }")] // Property assignment
    [InlineData("(Get-Item $DesktopPath).IsReadOnly = $true")] // Direct property assignment
    [InlineData("Get-ChildItem Env:")] // Non-FileSystem provider dump
    [InlineData("Get-Item Env:\\PATH")] // Non-FileSystem provider read
    [InlineData("Join-Path 'C:\\Users\\alice' '.ssh'")] // Bare sensitive segment
    [InlineData("Get-Content ('C:\\Users\\alice\\.s' + 'sh\\id_rsa')")] // Concatenated sensitive path caught at runtime
    [InlineData("using module Microsoft.PowerShell.Utility")] // using statement
    [InlineData("function Get-Content { Write-Output 'hijacked' }")] // function shadowing
    public async Task QueryPowerShell_AstValidator_RejectsUnsafeScripts(string unsafeScript)
    {
        var res = await PowerShellSafety.ExecuteValidatedQueryAsync(
            unsafeScript,
            timeoutSeconds: 10,
            maxOutputChars: 4000,
            CancellationToken.None);

        Assert.True(res.RejectedByPolicy, $"Expected policy rejection for: {unsafeScript}. Output: {res.Output}");
        Assert.NotEqual(0, res.ExitCode);
    }

    [Fact]
    public async Task QueryPowerShell_RuntimeProxy_FiltersSensitiveFilesFromDirectoryListings()
    {
        string testDir = Path.Combine(Path.GetTempPath(), $"nav_proxy_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDir);
        File.WriteAllText(Path.Combine(testDir, "notes.txt"), "safe note");
        File.WriteAllText(Path.Combine(testDir, ".env"), "SECRET_KEY=do_not_leak");
        File.WriteAllText(Path.Combine(testDir, "id_rsa"), "PRIVATE KEY");

        try
        {
            var res = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-ChildItem -Path '{testDir}' -Force | Select-Object -ExpandProperty Name",
                timeoutSeconds: 10,
                maxOutputChars: 4000,
                CancellationToken.None);

            Assert.False(res.RejectedByPolicy, res.Output);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("notes.txt", res.Output);
            Assert.DoesNotContain(".env", res.Output);
            Assert.DoesNotContain("id_rsa", res.Output);

            // Wildcard Get-Content and Select-String must reject resolved sensitive files
            var wildcardContent = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-Content -Path '{testDir}\\id_*'",
                timeoutSeconds: 10,
                maxOutputChars: 4000,
                CancellationToken.None);
            Assert.True(wildcardContent.RejectedByPolicy, wildcardContent.Output);
            Assert.DoesNotContain("PRIVATE KEY", wildcardContent.Output);

            var wildcardSelect = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Select-String -Pattern 'SECRET' -Path '{testDir}\\*'",
                timeoutSeconds: 10,
                maxOutputChars: 4000,
                CancellationToken.None);
            Assert.True(wildcardSelect.RejectedByPolicy, wildcardSelect.Output);
            Assert.DoesNotContain("do_not_leak", wildcardSelect.Output);
        }
        finally
        {
            Directory.Delete(testDir, recursive: true);
        }
    }

    [Fact]
    public async Task QueryPowerShell_ScrubsSecretEnvironmentVariablesFromChildProcess()
    {
        const string varName = "NAVIGATOR_UNIT_TEST_SECRET_KEY";
        Environment.SetEnvironmentVariable(varName, "super-secret-value-123");
        try
        {
            var res = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-Process -Id $PID | ForEach-Object {{ $_.StartInfo.EnvironmentVariables['{varName}'] }}",
                timeoutSeconds: 10,
                maxOutputChars: 4000,
                CancellationToken.None);

            Assert.DoesNotContain("super-secret-value-123", res.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }

    [Fact]
    public async Task QueryPowerShell_AstValidator_AllowsSafeReadOnlyQueries()
    {
        var res = await PowerShellSafety.ExecuteValidatedQueryAsync(
            "Get-Date | ForEach-Object { $_.Year } | ConvertTo-Json",
            timeoutSeconds: 10,
            maxOutputChars: 4000,
            CancellationToken.None);

        Assert.False(res.RejectedByPolicy, $"Unexpected rejection: {res.Output}");
        Assert.Equal(0, res.ExitCode);
        Assert.Contains(DateTime.Now.Year.ToString(), res.Output);
    }

    [Theory]
    [InlineData("Pause Spotify!", LocalFastPathAction.MediaPlayPause)]
    [InlineData("play music", LocalFastPathAction.MediaPlayPause)]
    [InlineData("mute", LocalFastPathAction.VolumeMute)]
    [InlineData("Show desktop.", LocalFastPathAction.ShowDesktop)]
    [InlineData("next song", LocalFastPathAction.MediaNextTrack)]
    public void LocalFastPath_MatchesExactShortPhrases(string phrase, LocalFastPathAction expected)
    {
        var match = LocalFastPathService.TryMatch(phrase);
        Assert.NotNull(match);
        Assert.Equal(expected, match!.Action);
    }

    [Theory]
    [InlineData("Go to the desktop and organize the icons.")]
    [InlineData("Pause Spotify and open Chrome")]
    [InlineData("Check every shortcut on the desktop and delete all the broken ones.")]
    public void LocalFastPath_DoesNotInterceptCompoundCommands(string phrase)
    {
        Assert.Null(LocalFastPathService.TryMatch(phrase));
    }

    [Fact]
    public void WindowFocus_ScoringRanksExactProcessAboveTitleContains()
    {
        int exactProc = WindowFocusService.ScoreWindowMatch("My Song - Spotify", "Spotify", "spotify");
        int titleContains = WindowFocusService.ScoreWindowMatch("Spotify Web Player - Chrome", "chrome", "spotify");
        int miss = WindowFocusService.ScoreWindowMatch("Notepad", "notepad", "spotify");

        Assert.True(exactProc > titleContains);
        Assert.Equal(0, miss);
    }

    [Fact]
    public async Task AgentController_HandlesRefusalStopReason_AsStoppedNotCompleted()
    {
        var handler = new StubHttpHandler(_ => """
            {
              "id": "msg_refusal",
              "type": "message",
              "role": "assistant",
              "stop_reason": "refusal",
              "content": [{ "type": "text", "text": "I cannot assist with that request." }],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """);

        using var client = new ClaudeAgentClient(handler);
        var capture = new FakeScreenCaptureService();
        var logs = new List<string>();
        var states = new List<AgentRunState>();

        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            capture,
            new FakeUiAutomationService(),
            new InputService(),
            new StubOverlayPresenter(),
            client,
            apiKeyProvider: () => "sk-ant-test");

        controller.LogMessage += m => logs.Add(m);
        controller.StateChanged += (s, _, _) => states.Add(s);

        await controller.RunAsync("Do something refused", dryRun: true, IntPtr.Zero, CancellationToken.None);

        Assert.Contains(logs, l => l.Contains("stop_reason=refusal"));
        Assert.DoesNotContain(logs, l => l.Contains("Completed (no further tool actions requested)"));
        Assert.Equal(AgentRunState.Stopped, states[^1]);
        Assert.Equal(1, capture.CaptureRegionCalls); // Single capture, no double StretchBlt
    }

    [Fact]
    public async Task AgentController_MutateTool_EnforcesApprovalGateAndMovingCacheBreakpoint()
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
                  "id": "msg_1",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "thinking", "thinking": "plan", "signature": "sig_1" },
                    {
                      "type": "tool_use",
                      "id": "toolu_mut_1",
                      "name": "run_powershell_mutate",
                      "input": {
                        "command": "Write-Output 'mutated'",
                        "reason": "Test mutation",
                        "target_paths": ["C:\\temp\\demo.txt"],
                        "reversible": false
                      }
                    }
                  ],
                  "usage": { "input_tokens": 800, "output_tokens": 50 }
                }
                """;
            }

            return """
            {
              "id": "msg_2",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "toolu_done", "name": "done", "input": { "summary": "Handled denial cleanly." } }
              ],
              "usage": { "input_tokens": 900, "output_tokens": 30 }
            }
            """;
        });

        ApprovalRequest? seenRequest = null;
        var approval = new StubApprovalService(req =>
        {
            seenRequest = req;
            return new ApprovalDecision(false, "Unit test deny");
        });

        using var client = new ClaudeAgentClient(handler);
        var capture = new FakeScreenCaptureService(nextDiffs: [1.0, 0.0]); // Turn 2 unchanged -> skip image
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", Effort = "medium", SkipScreenshotDiffThreshold = 0.0015 },
            capture,
            new FakeUiAutomationService(),
            new InputService(),
            new StubOverlayPresenter(),
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Run mutating test", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(seenRequest);
        Assert.Equal("Write-Output 'mutated'", seenRequest!.RawCommand);
        Assert.Equal(2, capturedPayloads.Count);
        Assert.Equal(2, capture.CaptureRegionCalls); // Strictly 1 capture per turn

        var req2 = capturedPayloads[1];
        Assert.Equal("medium", req2["output_config"]?["effort"]?.GetValue<string>());
        Assert.Equal("clear_tool_uses_20250919", req2["context_management"]?["edits"]?[0]?["type"]?.GetValue<string>());

        var msgs = req2["messages"]!.AsArray();
        Assert.Equal(3, msgs.Count);

        // Moving cache breakpoint sits on the last block of the newest user message (the restated user request,
        // which follows the tool result), NOT on the earlier user message
        Assert.Null(msgs[0]!["content"]!.AsArray()[^1]!["cache_control"]);
        var newestUserContent = msgs[2]!["content"]!.AsArray();
        Assert.Equal("tool_result", newestUserContent[0]!["type"]!.GetValue<string>());
        var lastBlock = newestUserContent[^1]!.AsObject();
        Assert.StartsWith(TrustBoundary.UserRequestMarker, lastBlock["text"]!.GetValue<string>());
        Assert.Equal("ephemeral", lastBlock["cache_control"]?["type"]?.GetValue<string>());

        // Preserved thinking block in assistant turn
        Assert.Contains(msgs[1]!["content"]!.AsArray(), b => b?["type"]?.GetValue<string>() == "thinking");

        // Unchanged screen after denied mutation skips image while keeping UIA text
        var toolResult = newestUserContent[0]!.AsObject();
        var trContent = toolResult["content"]!.AsArray();
        Assert.DoesNotContain(trContent, b => b?["type"]?.GetValue<string>() == "image");
        // The tool's own text and the turn's screen content are separate blocks inside the tool result.
        Assert.Contains("Screenshot omitted", trContent[^1]!["text"]!.GetValue<string>());
        Assert.True(toolResult["is_error"]?.GetValue<bool>());
    }

    [Fact]
    public async Task AgentController_MultiToolTurn_AttachesImageOnlyToLastToolResult()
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
                  "id": "msg_multi",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "tool_use", "id": "t1", "name": "wait", "input": { "duration_ms": 200, "reason": "first" } },
                    { "type": "tool_use", "id": "t2", "name": "screenshot", "input": { "reason": "need fresh view" } }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 40 }
                }
                """;
            }

            return """
            {
              "id": "msg_done",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t3", "name": "done", "input": { "summary": "ok" } }
              ],
              "usage": { "input_tokens": 500, "output_tokens": 20 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var capture = new FakeScreenCaptureService(nextDiffs: [1.0, 0.0]); // Even with diff=0.0, screenshot tool forces image
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            capture,
            new FakeUiAutomationService(),
            new InputService(),
            new StubOverlayPresenter(),
            client,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Multi tool check", dryRun: true, IntPtr.Zero, CancellationToken.None);

        var req2 = capturedPayloads[1];
        var userBlocks = req2["messages"]!.AsArray()[2]!["content"]!.AsArray();
        var toolResults = userBlocks.Where(b => b?["type"]?.GetValue<string>() == "tool_result").ToList();
        Assert.Equal(2, toolResults.Count);

        // First tool_result is plain text only (no image)
        Assert.True(toolResults[0]!["content"] is JsonValue);

        // Last tool_result carries text + forced image; the moving cache_control breakpoint sits on the
        // restated user request, which is the last block of the message
        var lastTr = toolResults[1]!.AsObject();
        Assert.StartsWith(TrustBoundary.UserRequestMarker, userBlocks[^1]!["text"]!.GetValue<string>());
        Assert.Equal("ephemeral", userBlocks[^1]!["cache_control"]?["type"]?.GetValue<string>());
        var lastContent = lastTr["content"]!.AsArray();
        Assert.Contains(lastContent, b => b?["type"]?.GetValue<string>() == "image");
    }

    [Fact]
    public async Task AgentController_MaxTokensWithoutTools_DoesNotReplayTruncatedThinkingBlock()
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
                  "id": "msg_trunc",
                  "type": "message",
                  "role": "assistant",
                  "stop_reason": "max_tokens",
                  "content": [
                    { "type": "thinking", "thinking": "incomplete unsigned thinking..." }
                  ],
                  "usage": { "input_tokens": 500, "output_tokens": 8192 }
                }
                """;
            }

            return """
            {
              "id": "msg_ok",
              "type": "message",
              "role": "assistant",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "recovered" } }
              ],
              "usage": { "input_tokens": 600, "output_tokens": 30 }
            }
            """;
        });

        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5" },
            new FakeScreenCaptureService(),
            new FakeUiAutomationService(),
            new InputService(),
            new StubOverlayPresenter(),
            client,
            apiKeyProvider: () => "sk-ant-test");

        await controller.RunAsync("Test truncation recovery", dryRun: true, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, capturedPayloads.Count);
        var assistantMsg = capturedPayloads[1]["messages"]!.AsArray()[1]!;
        var blocks = assistantMsg["content"]!.AsArray();
        Assert.DoesNotContain(blocks, b => b?["type"]?.GetValue<string>() == "thinking");
        Assert.Contains(blocks, b => b?["text"]?.GetValue<string>()?.Contains("truncated") == true);
    }

    private sealed class FakeScreenCaptureService : IScreenCaptureService
    {
        private readonly Queue<double> _diffs;
        private readonly ScreenScaleMap _map = new(0, 0, 3840, 2160, 1568, 882);

        public FakeScreenCaptureService(IEnumerable<double>? nextDiffs = null)
        {
            _diffs = new Queue<double>(nextDiffs ?? [1.0, 0.5, 0.5]);
        }

        public int CaptureRegionCalls { get; private set; }
        public int CommitBaselineCalls { get; private set; }

        public ScreenScaleMap GetCurrentScaleMap() => _map;
        public void ResetDiffBaseline() { }
        public void CommitDiffBaseline(ScreenCaptureFrame frame) => CommitBaselineCalls++;

        public ScreenCaptureFrame CapturePrimaryMonitor(bool updateBaseline = true) =>
            CaptureRegion(_map, updateBaseline, encodeJpeg: true);

        public ScreenCaptureFrame CaptureRegion(ScreenScaleMap scaleMap, bool updateBaseline = false, bool encodeJpeg = true)
        {
            CaptureRegionCalls++;
            double diff = _diffs.Count > 0 ? _diffs.Dequeue() : 0.0;
            byte[] fakeJpeg = encodeJpeg ? [0xFF, 0xD8, 0xFF, 0xD9] : Array.Empty<byte>();
            return new ScreenCaptureFrame
            {
                JpegBytes = fakeJpeg,
                Base64Jpeg = encodeJpeg ? Convert.ToBase64String(fakeJpeg) : string.Empty,
                BgraPixels = new byte[16],
                NativeBgraPixels = new byte[16],
                ScaleMap = scaleMap,
                DiffFromPrevious = diff
            };
        }

        public ScreenCaptureFrame EnsureJpegEncoded(ScreenCaptureFrame frame)
        {
            if (frame.JpegBytes.Length > 0)
            {
                return frame;
            }

            byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
            return new ScreenCaptureFrame
            {
                JpegBytes = fakeJpeg,
                Base64Jpeg = Convert.ToBase64String(fakeJpeg),
                BgraPixels = frame.BgraPixels,
                NativeBgraPixels = frame.NativeBgraPixels,
                ScaleMap = frame.ScaleMap,
                DiffFromPrevious = frame.DiffFromPrevious
            };
        }

        public Task<DriftCheckResult> EvaluatePreClickDriftAsync(
            ScreenCaptureFrame decisionFrame,
            int targetPhysicalX,
            int targetPhysicalY,
            CancellationToken ct) =>
            Task.FromResult(new DriftCheckResult(true, 0.0, 0.0, 160, 120, "Stable"));

        public NativeZoomCrop CaptureNativeZoomCrop(
            ScreenScaleMap scaleMap,
            double modelCenterX,
            double modelCenterY,
            int desiredPhysicalWidth = 640,
            int desiredPhysicalHeight = 400,
            byte[]? existingNativeBgra = null) =>
            new()
            {
                JpegBytes = [0xFF, 0xD8, 0xFF, 0xD9],
                Base64Jpeg = "/9j/2Q==",
                PhysicalLeft = 0,
                PhysicalTop = 0,
                PhysicalWidth = desiredPhysicalWidth,
                PhysicalHeight = desiredPhysicalHeight,
                ModelLeft = 0,
                ModelTop = 0,
                ModelRight = 200,
                ModelBottom = 150
            };

        public Task<UiSettleResult> WaitForUiSettleDetailedAsync(
            int initialDelayMs,
            int maxWaitMs,
            CancellationToken cancellationToken,
            double settleThreshold = 0.0020) =>
            Task.FromResult(new UiSettleResult(0.0, true, 150));

        public Task<double> WaitForUiSettleAsync(int initialDelayMs, int maxWaitMs, CancellationToken cancellationToken, double settleThreshold = 0.0020) =>
            Task.FromResult(0.0);
    }

    private sealed class FakeUiAutomationService : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(
            ScreenScaleMap scaleMap,
            IntPtr preferredFallbackWindow,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext
            {
                SnapshotId = 1,
                WindowTitle = "TestWindow",
                ProcessName = "testapp",
                Elements = []
            });

        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(
            int snapshotId,
            int elementId,
            ScreenScaleMap scaleMap,
            CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, string.Empty, string.Empty, false, IntPtr.Zero, "Not found"));

        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(
            int snapshotId,
            int elementId,
            Rect clickedLivePhysicalBounds,
            int maxPollMs,
            CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));

        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(null);

        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, string.Empty, string.Empty, Rect.Empty, false));

        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }

    private sealed class StubOverlayPresenter : IOverlayPresenter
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

    private sealed class StubApprovalService : IApprovalService
    {
        private readonly Func<ApprovalRequest, ApprovalDecision> _decider;
        public StubApprovalService(Func<ApprovalRequest, ApprovalDecision> decider) => _decider = decider;
        public Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(_decider(request));
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<string, string> _responder;
        public StubHttpHandler(Func<string, string> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responder(body), Encoding.UTF8, "application/json")
            };
        }
    }
}
