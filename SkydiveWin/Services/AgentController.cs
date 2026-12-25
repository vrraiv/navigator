using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Orchestrates the multi-turn screen-observation -> Claude Messages API -> overlay preview -> Win32 input loop.
/// </summary>
public sealed class AgentController : IAgentController
{
    private readonly AppSettings _settings;
    private readonly ScreenCaptureService _screenCapture;
    private readonly UiAutomationService _uiAutomation;
    private readonly InputService _inputService;
    private readonly OverlayWindow _overlayWindow;
    private readonly ClaudeAgentClient _claudeClient;
    private readonly Func<string?> _apiKeyProvider;

    private TokenUsageSnapshot _sessionUsage = TokenUsageSnapshot.Zero;
    private int _runningFlag;
    private List<JsonObject>? _resumableHistory;
    private List<JsonObject>? _resumablePendingToolResults;
    private string? _resumableInstruction;
    private bool _resumableDryRun;
    private IntPtr _resumablePreferredTargetWindow;
    private int _completedTurnsSoFar;

    public AgentController(
        AppSettings settings,
        ScreenCaptureService screenCapture,
        UiAutomationService uiAutomation,
        InputService inputService,
        OverlayWindow overlayWindow,
        ClaudeAgentClient claudeClient,
        Func<string?>? apiKeyProvider = null)
    {
        _settings = settings;
        _screenCapture = screenCapture;
        _uiAutomation = uiAutomation;
        _inputService = inputService;
        _overlayWindow = overlayWindow;
        _claudeClient = claudeClient;
        _apiKeyProvider = apiKeyProvider ?? AppSettings.ResolveAnthropicApiKey;
    }

    public bool IsRunning => Interlocked.CompareExchange(ref _runningFlag, 0, 0) == 1;
    public bool CanContinue => !IsRunning && _resumableHistory is { Count: > 0 } && !string.IsNullOrWhiteSpace(_resumableInstruction);

    public TokenUsageSnapshot SessionUsage => _sessionUsage;

    public event Action<string>? LogMessage;
    public event Action<AgentRunState, TokenUsageSnapshot, bool>? StateChanged;

    public Task RunAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        CancellationToken cancellationToken)
    {
        ClearResumableState();
        return ExecuteLoopAsync(
            instruction,
            dryRun,
            preferredTargetWindow,
            new List<JsonObject>(),
            new List<JsonObject>(),
            startTurnOffset: 0,
            cancellationToken);
    }

    public Task ContinueAsync(CancellationToken cancellationToken)
    {
        if (!CanContinue || _resumableHistory is null || _resumablePendingToolResults is null || _resumableInstruction is null)
        {
            throw new InvalidOperationException("No paused run is available to continue.");
        }

        string instruction = _resumableInstruction;
        bool dryRun = _resumableDryRun;
        IntPtr targetWindow = _resumablePreferredTargetWindow;
        var history = _resumableHistory;
        var pending = _resumablePendingToolResults;
        int offset = _completedTurnsSoFar;

        ClearResumableState();
        Log($"Continuing task for up to {_settings.MaxTurns} more turns: \"{instruction}\"");

        return ExecuteLoopAsync(
            instruction,
            dryRun,
            targetWindow,
            history,
            pending,
            startTurnOffset: offset,
            cancellationToken);
    }

    private void ClearResumableState()
    {
        _resumableHistory = null;
        _resumablePendingToolResults = null;
        _resumableInstruction = null;
        _completedTurnsSoFar = 0;
    }

    private async Task ExecuteLoopAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        List<JsonObject> history,
        List<JsonObject> pendingToolResults,
        int startTurnOffset,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _runningFlag, 1) == 1)
        {
            throw new InvalidOperationException("An agent run is already in progress.");
        }

        try
        {
            string? apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException(
                    "ANTHROPIC_API_KEY is not set. Export ANTHROPIC_API_KEY in your environment and try again.");
            }

            if (startTurnOffset == 0)
            {
                _screenCapture.ResetDiffBaseline();
                Log(dryRun
                    ? $"Starting DRY RUN (Overlay Only): \"{instruction}\""
                    : $"Starting task: \"{instruction}\"");
            }

            double runStartCost = _sessionUsage.EstimatedCostUsd;
            int totalTurnBudget = startTurnOffset + _settings.MaxTurns;
            int consecutiveTruncations = 0;

            for (int turn = startTurnOffset + 1; turn <= totalTurnBudget; turn++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                double runCostSoFar = _sessionUsage.EstimatedCostUsd - runStartCost;
                if (runCostSoFar >= _settings.MaxCostUsd)
                {
                    Log($"Stopped: session run cost (${runCostSoFar:F4}) reached MaxCostUsd (${_settings.MaxCostUsd:F2}).");
                    EmitState(AgentRunState.Stopped, dryRun);
                    return;
                }

                EmitState(AgentRunState.Thinking, dryRun);

                // 1. Capture 1280x720 JPEG screenshot + foreground UIA elements
                var frame = await Task.Run(() => _screenCapture.CapturePrimaryMonitor(updateBaseline: true), cancellationToken);
                var uiContext = await _uiAutomation.ExtractForegroundContextAsync(
                    frame.ScaleMap,
                    preferredTargetWindow,
                    cancellationToken);

                string windowDesc = string.IsNullOrWhiteSpace(uiContext.WindowTitle)
                    ? (string.IsNullOrWhiteSpace(uiContext.ProcessName) ? "Desktop" : uiContext.ProcessName)
                    : uiContext.WindowTitle;

                Log($"Turn {turn}/{totalTurnBudget} · Screen {frame.ScaleMap.PhysicalWidth}×{frame.ScaleMap.PhysicalHeight} -> 1280×720 " +
                    $"(diff {frame.DiffFromPrevious:P1}) · UIA: {uiContext.Elements.Count} controls in \"{Truncate(windowDesc, 38)}\"");

                // 2. Build user message (tool_result blocks MUST come first if replying to tool_use)
                var userContent = new JsonArray();
                foreach (var tr in pendingToolResults)
                {
                    userContent.Add(tr);
                }
                pendingToolResults.Clear();

                userContent.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = "image/jpeg",
                        ["data"] = frame.Base64Jpeg
                    }
                });

                string statePrompt = BuildTurnContextText(
                    instruction,
                    turn,
                    totalTurnBudget,
                    dryRun,
                    frame,
                    uiContext);

                userContent.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = statePrompt
                });

                history.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = userContent
                });

                // 3. Call Anthropic Messages API
                var response = await _claudeClient.SendTurnAsync(
                    apiKey,
                    _settings.Model,
                    history,
                    cancellationToken);

                // 4. Update token & dollar cost telemetry
                double turnCost = _settings.EstimateCostUsd(
                    response.InputTokens,
                    response.OutputTokens,
                    response.CacheCreationInputTokens,
                    response.CacheReadInputTokens);

                _sessionUsage = _sessionUsage.Add(
                    response.InputTokens,
                    response.OutputTokens,
                    response.CacheCreationInputTokens,
                    response.CacheReadInputTokens,
                    turnCost);

                EmitState(AgentRunState.Thinking, dryRun);

                foreach (string text in response.TextBlocks)
                {
                    Log($"Claude: {Truncate(text, 180)}");
                }

                if (response.RawAssistantContent.Count > 0)
                {
                    history.Add(new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = response.RawAssistantContent
                    });
                }

                if (response.ToolCalls.Count == 0)
                {
                    if (response.StopReason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase))
                    {
                        consecutiveTruncations++;
                        if (consecutiveTruncations <= 2 && turn < totalTurnBudget)
                        {
                            Log($"Model response hit max_tokens before emitting an action (retry {consecutiveTruncations}/2)...");
                            if (response.RawAssistantContent.Count == 0)
                            {
                                // Keep alternating user/assistant turns valid before nudging on next iteration.
                                history.Add(new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["type"] = "text",
                                            ["text"] = "(response truncated at max_tokens)"
                                        }
                                    }
                                });
                            }

                            continue;
                        }

                        Log("Stopped: model response repeatedly truncated at max_tokens before emitting an action.");
                        EmitState(AgentRunState.Stopped, dryRun);
                        return;
                    }

                    Log("Completed (no further tool actions requested).");
                    EmitState(AgentRunState.Idle, dryRun);
                    return;
                }

                consecutiveTruncations = 0;

                // 5. Execute each tool call with 300ms visual overlay preview + UI settle wait
                bool taskDone = false;
                foreach (var toolCall in response.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var (resultText, isError, isDone) = await ExecuteToolCallAsync(
                        toolCall,
                        frame.ScaleMap,
                        dryRun,
                        cancellationToken);

                    var trObj = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = toolCall.Id,
                        ["content"] = resultText
                    };

                    if (isError)
                    {
                        trObj["is_error"] = true;
                    }

                    pendingToolResults.Add(trObj);

                    if (isDone)
                    {
                        taskDone = true;
                    }
                }

                if (taskDone)
                {
                    EmitState(AgentRunState.Idle, dryRun);
                    return;
                }
            }

            // Save conversation state so the user can click Continue to resume seamlessly.
            _resumableHistory = history;
            _resumablePendingToolResults = pendingToolResults;
            _resumableInstruction = instruction;
            _resumableDryRun = dryRun;
            _resumablePreferredTargetWindow = preferredTargetWindow;
            _completedTurnsSoFar = totalTurnBudget;

            Log($"Reached turn limit ({totalTurnBudget}). Click Continue to resume for {_settings.MaxTurns} more turns.");
            EmitState(AgentRunState.Idle, dryRun);
        }
        finally
        {
            Interlocked.Exchange(ref _runningFlag, 0);
        }
    }

    private async Task<(string ResultText, bool IsError, bool IsDone)> ExecuteToolCallAsync(
        ClaudeToolCall call,
        ScreenScaleMap scaleMap,
        bool dryRun,
        CancellationToken ct)
    {
        try
        {
            string name = call.Name;
            var input = call.Input;
            int previewMs = Math.Clamp(_settings.OverlayPreviewDelayMs, 100, 1500);

            switch (name)
            {
                case "click":
                case "double_click":
                case "right_click":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    string label = GetOptionalString(input, "label") ?? $"{name} ({mx},{my})";
                    var modifiers = name == "click" ? GetOptionalStringList(input, "modifiers") : null;
                    string modPrefix = modifiers is { Count: > 0 } ? string.Join("+", modifiers) + "+" : string.Empty;
                    var (px, py) = scaleMap.ModelToPhysical(mx, my);

                    OverlayAccent accent = dryRun
                        ? OverlayAccent.DryRun
                        : name switch
                        {
                            "double_click" => OverlayAccent.DoubleClick,
                            "right_click" => OverlayAccent.RightClick,
                            _ => OverlayAccent.Click
                        };

                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlayWindow.ShowTargetHighlight(
                        px,
                        py,
                        dryRun ? $"[DRY] {modPrefix}{label}" : $"{modPrefix}{label}",
                        accent,
                        durationMs: dryRun ? 1300 : previewMs + 550);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would {modPrefix}{name} \"{label}\" at model ({mx}, {my}) -> physical ({px}, {py})");
                        await Task.Delay(250, ct);
                        return (BuildDryRunResult(modPrefix + name, mx, my), false, false);
                    }

                    Log($"{modPrefix}{name} \"{label}\" at ({mx}, {my}) -> physical ({px}, {py})");
                    if (name == "double_click")
                    {
                        await _inputService.DoubleClickAsync(px, py, ct);
                    }
                    else if (name == "right_click")
                    {
                        await _inputService.RightClickAsync(px, py, ct);
                    }
                    else
                    {
                        await _inputService.LeftClickAsync(px, py, ct, modifiers);
                    }

                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 400, ct);
                    return ($"Executed {modPrefix}{name} at ({mx}, {my}) [physical ({px}, {py})]. UI settled (residual diff {settleDiff:P2}).", false, false);
                }

                case "drag":
                {
                    int sx = GetRequiredInt(input, "start_x");
                    int sy = GetRequiredInt(input, "start_y");
                    int ex = GetRequiredInt(input, "end_x");
                    int ey = GetRequiredInt(input, "end_y");
                    string label = GetOptionalString(input, "label") ?? $"Drag ({sx},{sy})->({ex},{ey})";

                    var (psx, psy) = scaleMap.ModelToPhysical(sx, sy);
                    var (pex, pey) = scaleMap.ModelToPhysical(ex, ey);
                    int boxX = Math.Min(psx, pex);
                    int boxY = Math.Min(psy, pey);
                    int boxW = Math.Max(12, Math.Abs(pex - psx));
                    int boxH = Math.Max(12, Math.Abs(pey - psy));

                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlayWindow.ShowBoundingBox(
                        boxX,
                        boxY,
                        boxW,
                        boxH,
                        dryRun ? $"[DRY] {label}" : label,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.Click,
                        durationMs: dryRun ? 1300 : previewMs + 600);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would drag \"{label}\" from ({sx}, {sy}) to ({ex}, {ey})");
                        await Task.Delay(250, ct);
                        return ($"Dry Run (Overlay Only) active: previewed drag from ({sx}, {sy}) to ({ex}, {ey}) without injecting mouse input.", false, false);
                    }

                    Log($"Dragging \"{label}\" from ({sx}, {sy}) to ({ex}, {ey})");
                    await _inputService.DragAsync(psx, psy, pex, pey, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 400, ct);
                    return ($"Dragged from ({sx}, {sy}) to ({ex}, {ey}). UI settled (residual diff {settleDiff:P2}).", false, false);
                }

                case "run_powershell":
                {
                    string command = GetOptionalString(input, "command") ?? string.Empty;
                    string reason = GetOptionalString(input, "reason") ?? "PowerShell operation";
                    int timeoutSec = Math.Clamp(GetOptionalInt(input, "timeout_seconds") ?? 15, 5, 45);

                    if (string.IsNullOrWhiteSpace(command))
                    {
                        return ("PowerShell command was empty.", true, false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would run PowerShell ({reason}): {Truncate(command.Replace('\n', ' '), 120)}");
                        await Task.Delay(200, ct);
                        return ($"Dry Run (Overlay Only) active: skipped running PowerShell command ({reason}).", false, false);
                    }

                    Log($"PowerShell ({reason}): {Truncate(command.Replace('\r', ' ').Replace('\n', ' '), 120)}");
                    var (exitCode, outputText, timedOut) = await ExecutePowerShellAsync(command, timeoutSec, ct);

                    string statusNote = timedOut
                        ? $"Timed out after {timeoutSec}s."
                        : $"ExitCode={exitCode}.";
                    Log($"PowerShell finished ({statusNote} {outputText.Length} chars output).");

                    bool isErr = timedOut || exitCode != 0;
                    string resultBody = string.IsNullOrWhiteSpace(outputText)
                        ? $"{statusNote} (no output)"
                        : $"{statusNote}\n{outputText}";

                    return (resultBody, isErr, false);
                }

                case "type_text":
                {
                    string text = GetOptionalString(input, "text") ?? string.Empty;
                    int? mx = GetOptionalInt(input, "x");
                    int? my = GetOptionalInt(input, "y");
                    bool pressEnter = GetOptionalBool(input, "press_enter") ?? false;
                    string label = GetOptionalString(input, "label") ?? $"Type \"{Truncate(text, 18)}\"";

                    EmitState(AgentRunState.Typing, dryRun);

                    if (mx.HasValue && my.HasValue)
                    {
                        var (px, py) = scaleMap.ModelToPhysical(mx.Value, my.Value);
                        _overlayWindow.ShowTargetHighlight(
                            px,
                            py,
                            dryRun ? $"[DRY] {label}" : label,
                            dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                            durationMs: dryRun ? 1300 : previewMs + 600);

                        await Task.Delay(previewMs, ct);

                        if (!dryRun)
                        {
                            await _inputService.LeftClickAsync(px, py, ct);
                            await Task.Delay(80, ct);
                        }
                    }

                    if (dryRun)
                    {
                        string where = mx.HasValue && my.HasValue ? $" after clicking ({mx}, {my})" : string.Empty;
                        Log($"[DRY RUN] Would type \"{Truncate(text, 40)}\"{where} (press_enter={pressEnter})");
                        await Task.Delay(250, ct);
                        return ($"Dry Run (Overlay Only) active: previewed typing \"{Truncate(text, 40)}\" without injecting keystrokes. Screen did not change.", false, false);
                    }

                    Log($"Typing \"{Truncate(text, 45)}\" (press_enter={pressEnter})");
                    await _inputService.TypeTextAsync(text, ct);
                    if (pressEnter)
                    {
                        await Task.Delay(40, ct);
                        await _inputService.PressKeyAsync("Enter", ct);
                    }

                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(160, _settings.SettleDelayMs + 350, ct);
                    return ($"Typed {text.Length} characters (press_enter={pressEnter}). UI settled (residual diff {settleDiff:P2}).", false, false);
                }

                case "press_key":
                {
                    string key = GetOptionalString(input, "key") ?? string.Empty;
                    EmitState(AgentRunState.Typing, dryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would press key \"{key}\"");
                        await Task.Delay(250, ct);
                        return ($"Dry Run (Overlay Only) active: skipped injecting key '{key}'. Screen did not change.", false, false);
                    }

                    Log($"Pressing key \"{key}\"");
                    await _inputService.PressKeyAsync(key, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(160, _settings.SettleDelayMs + 350, ct);
                    return ($"Pressed key '{key}'. UI settled (residual diff {settleDiff:P2}).", false, false);
                }

                case "scroll":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    string direction = GetOptionalString(input, "direction") ?? "down";
                    int amount = GetOptionalInt(input, "amount") ?? 3;
                    var (px, py) = scaleMap.ModelToPhysical(mx, my);

                    EmitState(AgentRunState.Scrolling, dryRun);
                    _overlayWindow.ShowTargetHighlight(
                        px,
                        py,
                        dryRun ? $"[DRY] Scroll {direction} ×{amount}" : $"Scroll {direction} ×{amount}",
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.Scroll,
                        durationMs: dryRun ? 1200 : previewMs + 500);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would scroll {direction} ×{amount} at ({mx}, {my}) -> physical ({px}, {py})");
                        await Task.Delay(200, ct);
                        return (BuildDryRunResult("scroll", mx, my), false, false);
                    }

                    Log($"Scrolling {direction} ×{amount} at ({mx}, {my})");
                    await _inputService.ScrollAsync(px, py, direction, amount, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 350, ct);
                    return ($"Scrolled {direction} by {amount} notches at ({mx}, {my}). UI settled (residual diff {settleDiff:P2}).", false, false);
                }

                case "draw_annotation":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    int? mw = GetOptionalInt(input, "width");
                    int? mh = GetOptionalInt(input, "height");
                    string label = GetOptionalString(input, "label") ?? "Highlight";
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1800, 400, 8000);

                    var (px, py) = scaleMap.ModelToPhysical(mx, my);
                    EmitState(AgentRunState.Annotating, dryRun);

                    if (mw.HasValue && mh.HasValue && mw.Value > 4 && mh.Value > 4)
                    {
                        var (pw, ph) = scaleMap.ModelSizeToPhysical(mw.Value, mh.Value);
                        _overlayWindow.ShowBoundingBox(px, py, pw, ph, label, OverlayAccent.Annotation, durationMs);
                        Log($"Annotated box \"{label}\" at ({mx}, {my}, {mw}×{mh})");
                    }
                    else
                    {
                        _overlayWindow.ShowTargetHighlight(px, py, label, OverlayAccent.Annotation, durationMs);
                        Log($"Annotated target \"{label}\" at ({mx}, {my})");
                    }

                    await Task.Delay(Math.Min(durationMs, 450), ct);
                    return ($"Drew overlay annotation '{label}' at ({mx}, {my}) for {durationMs}ms.", false, false);
                }

                case "wait":
                {
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1000, 200, 5000);
                    string reason = GetOptionalString(input, "reason") ?? "UI update";
                    EmitState(AgentRunState.Waiting, dryRun);
                    Log($"Waiting {durationMs}ms ({reason})");
                    await Task.Delay(durationMs, ct);
                    return ($"Waited {durationMs}ms.", false, false);
                }

                case "done":
                {
                    string summary = GetOptionalString(input, "summary") ?? "Task complete.";
                    Log($"Done: {summary}");
                    return (summary, false, true);
                }

                default:
                    Log($"Unknown tool call '{name}'.");
                    return ($"Unsupported tool '{name}'.", true, false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Tool '{call.Name}' failed: {ex.Message}");
            return ($"Tool execution error: {ex.Message}", true, false);
        }
    }

    private static string BuildTurnContextText(
        string instruction,
        int turn,
        int maxTurns,
        bool dryRun,
        ScreenCaptureFrame frame,
        ForegroundUiContext uiContext)
    {
        string modeNote = dryRun
            ? "MODE: Dry Run (Overlay Only) is ENABLED. Your tool calls will draw visual highlights on the user's screen without injecting OS clicks/keys. Preview the target action(s) clearly and call done once you have shown where to act.\n"
            : string.Empty;

        string diffNote = turn == 1
            ? "Initial frame."
            : frame.DiffFromPrevious < 0.002
                ? $"Frame change since previous turn: {frame.DiffFromPrevious:P2} (screen appears unchanged)."
                : $"Frame change since previous turn: {frame.DiffFromPrevious:P2}.";

        return $"""
            User instruction: {instruction}
            Turn: {turn}/{maxTurns}
            {modeNote}Screenshot coordinate space: 1280x720 (physical monitor {frame.ScaleMap.PhysicalWidth}x{frame.ScaleMap.PhysicalHeight}).
            {diffNote}
            Foreground window UI Automation snapshot (scaled to 1280x720):
            {uiContext.ToCompactJson()}
            """;
    }

    private static string BuildDryRunResult(string toolName, int mx, int my) =>
        $"Dry Run (Overlay Only) active: drew target highlight for {toolName} at ({mx}, {my}) on the transparent overlay without injecting OS input, so the screen state did not change. Call done if your visual preview is complete, or preview the next target.";

    private void Log(string message) => LogMessage?.Invoke(message);

    private void EmitState(AgentRunState state, bool dryRun) =>
        StateChanged?.Invoke(state, _sessionUsage, dryRun);

    private static int GetRequiredInt(JsonObject obj, string key) =>
        GetOptionalInt(obj, key)
        ?? throw new ArgumentException($"Missing required integer parameter '{key}'.");

    private static int? GetOptionalInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out int i))
            {
                return i;
            }

            if (val.TryGetValue<double>(out double d))
            {
                return (int)Math.Round(d);
            }

            if (val.TryGetValue<string>(out string? s) && double.TryParse(s, out double parsed))
            {
                return (int)Math.Round(parsed);
            }
        }

        return null;
    }

    private static string? GetOptionalString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out JsonNode? node) && node is JsonValue val && val.TryGetValue<string>(out string? s)
            ? s
            : null;

    private static bool? GetOptionalBool(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out JsonNode? node) && node is JsonValue val && val.TryGetValue<bool>(out bool b)
            ? b
            : null;

    private static List<string>? GetOptionalStringList(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonArray arr)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out string? s) && !string.IsNullOrWhiteSpace(s))
            {
                list.Add(s.Trim());
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static async Task<(int ExitCode, string Output, bool TimedOut)> ExecutePowerShellAsync(
        string command,
        int timeoutSeconds,
        CancellationToken ct)
    {
        const int maxOutputChars = 4000;
        string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && stdout.Length < maxOutputChars)
            {
                stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null && stderr.Length < maxOutputChars)
            {
                stderr.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors if process already exited.
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors on user cancellation.
            }

            throw;
        }

        string combined = stdout.ToString().Trim();
        string errText = stderr.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(errText))
        {
            combined = string.IsNullOrWhiteSpace(combined)
                ? $"STDERR:\n{errText}"
                : $"{combined}\nSTDERR:\n{errText}";
        }

        if (combined.Length > maxOutputChars)
        {
            combined = combined[..maxOutputChars] + "\n...[output truncated]";
        }

        int exitCode = timedOut ? -1 : process.ExitCode;
        return (exitCode, combined, timedOut);
    }

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLen
            ? value
            : value[..(maxLen - 3)] + "...";
}
