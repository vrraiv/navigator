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

    public TokenUsageSnapshot SessionUsage => _sessionUsage;

    public event Action<string>? LogMessage;
    public event Action<AgentRunState, TokenUsageSnapshot, bool>? StateChanged;

    public async Task RunAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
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

            _screenCapture.ResetDiffBaseline();
            var history = new List<JsonObject>();
            var pendingToolResults = new List<JsonObject>();
            double runStartCost = _sessionUsage.EstimatedCostUsd;

            Log(dryRun
                ? $"Starting DRY RUN (Overlay Only): \"{instruction}\""
                : $"Starting task: \"{instruction}\"");

            for (int turn = 1; turn <= _settings.MaxTurns; turn++)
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

                Log($"Turn {turn}/{_settings.MaxTurns} · Screen {frame.ScaleMap.PhysicalWidth}×{frame.ScaleMap.PhysicalHeight} -> 1280×720 " +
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
                    _settings.MaxTurns,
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
                    Log("Completed (no further tool actions requested).");
                    EmitState(AgentRunState.Idle, dryRun);
                    return;
                }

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

            Log($"Reached maximum turns ({_settings.MaxTurns}). Stopping.");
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
                        dryRun ? $"[DRY] {label}" : label,
                        accent,
                        durationMs: dryRun ? 1300 : previewMs + 550);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would {name} \"{label}\" at model ({mx}, {my}) -> physical ({px}, {py})");
                        await Task.Delay(250, ct);
                        return (BuildDryRunResult(name, mx, my), false, false);
                    }

                    Log($"{name} \"{label}\" at ({mx}, {my}) -> physical ({px}, {py})");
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
                        await _inputService.LeftClickAsync(px, py, ct);
                    }

                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 400, ct);
                    return ($"Executed {name} at ({mx}, {my}) [physical ({px}, {py})]. UI settled (residual diff {settleDiff:P2}).", false, false);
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

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLen
            ? value
            : value[..(maxLen - 3)] + "...";
}
