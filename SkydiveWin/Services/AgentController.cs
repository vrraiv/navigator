using System.Diagnostics;
using System.Text.Json.Nodes;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Orchestrates the multi-turn screen-observation -> Claude Messages API -> overlay preview -> Win32/PowerShell loop
/// using strictly append-only conversation history with screenshots attached to the last tool_result per turn.
/// </summary>
public sealed class AgentController : IAgentController
{
    private readonly AppSettings _settings;
    private readonly IScreenCaptureService _screenCapture;
    private readonly IUiAutomationService _uiAutomation;
    private readonly InputService _inputService;
    private readonly IOverlayPresenter _overlay;
    private readonly ClaudeAgentClient _claudeClient;
    private readonly IApprovalService? _approvalService;
    private readonly WindowFocusService _windowFocus;
    private readonly LocalFastPathService _fastPath;
    private readonly Func<string?> _apiKeyProvider;

    private TokenUsageSnapshot _sessionUsage = TokenUsageSnapshot.Zero;
    private int _runningFlag;
    private List<JsonObject>? _resumableHistory;
    private List<JsonObject>? _resumablePendingToolResults;
    private string? _resumableInstruction;
    private bool _resumableDryRun;
    private IntPtr _resumablePreferredTargetWindow;
    private ScreenScaleMap _resumableScaleMap;
    private int _resumableLastImageTurn;
    private int _completedTurnsSoFar;

    public AgentController(
        AppSettings settings,
        IScreenCaptureService screenCapture,
        IUiAutomationService uiAutomation,
        InputService inputService,
        IOverlayPresenter overlay,
        ClaudeAgentClient claudeClient,
        IApprovalService? approvalService = null,
        WindowFocusService? windowFocus = null,
        LocalFastPathService? fastPath = null,
        Func<string?>? apiKeyProvider = null)
    {
        _settings = settings;
        _screenCapture = screenCapture;
        _uiAutomation = uiAutomation;
        _inputService = inputService;
        _overlay = overlay;
        _claudeClient = claudeClient;
        _approvalService = approvalService;
        _windowFocus = windowFocus ?? new WindowFocusService();
        _fastPath = fastPath ?? new LocalFastPathService();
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
            lastImageTurn: 0,
            initialScaleMap: null,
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
        int lastImgTurn = _resumableLastImageTurn;
        ScreenScaleMap scaleMap = _resumableScaleMap;

        ClearResumableState();
        Log($"Continuing task for up to {_settings.MaxTurns} more turns: \"{instruction}\"");

        return ExecuteLoopAsync(
            instruction,
            dryRun,
            targetWindow,
            history,
            pending,
            startTurnOffset: offset,
            lastImageTurn: lastImgTurn,
            initialScaleMap: scaleMap,
            cancellationToken);
    }

    private void ClearResumableState()
    {
        _resumableHistory = null;
        _resumablePendingToolResults = null;
        _resumableInstruction = null;
        _completedTurnsSoFar = 0;
        _resumableLastImageTurn = 0;
    }

    private async Task ExecuteLoopAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        List<JsonObject> history,
        List<JsonObject> pendingToolResults,
        int startTurnOffset,
        int lastImageTurn,
        ScreenScaleMap? initialScaleMap,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _runningFlag, 1) == 1)
        {
            throw new InvalidOperationException("An agent run is already in progress.");
        }

        try
        {
            // Tier-0 local exact-match fast-path (0 tokens, <50ms) for fresh runs
            if (startTurnOffset == 0)
            {
                var fastMatch = LocalFastPathService.TryMatch(instruction);
                if (fastMatch is not null)
                {
                    EmitState(AgentRunState.Typing, dryRun);
                    string summary = await _fastPath.ExecuteAsync(fastMatch, _inputService, dryRun, cancellationToken);
                    Log(summary);
                    _overlay.ShowToast(
                        dryRun ? "Fast Path (Dry Run)" : "Fast Path · 0 tokens",
                        fastMatch.Description,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                        durationMs: 3000);
                    EmitState(AgentRunState.Idle, dryRun);
                    return;
                }
            }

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
            IntPtr activeTargetWindow = preferredTargetWindow;
            ScreenScaleMap activeScaleMap = initialScaleMap ?? _screenCapture.GetCurrentScaleMap();
            bool forceNextScreenshot = false;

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

                // 1. Capture screen once (encoding JPEG and committing diff baseline only when we send the image)
                bool mustSendImage = turn == 1 || lastImageTurn == 0 || forceNextScreenshot || pendingToolResults.Count == 0;
                var rawFrame = await Task.Run(
                    () => _screenCapture.CaptureRegion(
                        _screenCapture.GetCurrentScaleMap(),
                        updateBaseline: false,
                        encodeJpeg: false),
                    cancellationToken);

                bool includeImage = mustSendImage || rawFrame.DiffFromPrevious >= _settings.SkipScreenshotDiffThreshold;
                ScreenCaptureFrame frame = rawFrame;
                if (includeImage)
                {
                    // Reuse the already-captured BGRA frame (no second StretchBlt) and commit it as the new baseline.
                    frame = await Task.Run(() =>
                    {
                        var encoded = _screenCapture.EnsureJpegEncoded(rawFrame);
                        _screenCapture.CommitDiffBaseline(encoded);
                        return encoded;
                    }, cancellationToken);
                    lastImageTurn = turn;
                }

                activeScaleMap = frame.ScaleMap;
                forceNextScreenshot = false;

                var uiContext = await _uiAutomation.ExtractForegroundContextAsync(
                    frame.ScaleMap,
                    activeTargetWindow,
                    cancellationToken);

                string windowDesc = string.IsNullOrWhiteSpace(uiContext.WindowTitle)
                    ? (string.IsNullOrWhiteSpace(uiContext.ProcessName) ? "Desktop" : uiContext.ProcessName)
                    : uiContext.WindowTitle;

                string imgNote = includeImage ? $"{frame.ScaleMap.TargetWidth}×{frame.ScaleMap.TargetHeight}" : "image skipped";
                Log($"Turn {turn}/{totalTurnBudget} · Screen {frame.ScaleMap.PhysicalWidth}×{frame.ScaleMap.PhysicalHeight} -> {imgNote} " +
                    $"(diff {frame.DiffFromPrevious:P2}) · UIA: {uiContext.Elements.Count} controls in \"{Truncate(windowDesc, 38)}\"");

                // 2. Append user turn (strictly append-only):
                //    - When replying to tool_use, attach the fresh screenshot + UIA context inside the LAST tool_result.
                //    - On Turn 1 (or max_tokens retry with no pending tool results), send a plain user message with the image.
                string statePrompt = BuildTurnContextText(
                    instruction,
                    turn,
                    totalTurnBudget,
                    dryRun,
                    frame,
                    uiContext,
                    includeImage,
                    lastImageTurn);

                var userContent = new JsonArray();
                if (pendingToolResults.Count > 0)
                {
                    for (int i = 0; i < pendingToolResults.Count; i++)
                    {
                        var tr = pendingToolResults[i];
                        if (i == pendingToolResults.Count - 1)
                        {
                            AttachObservationToToolResult(tr, statePrompt, includeImage ? frame.Base64Jpeg : null);
                        }

                        userContent.Add(tr);
                    }

                    pendingToolResults.Clear();
                }
                else
                {
                    if (includeImage)
                    {
                        userContent.Add(BuildImageBlock(frame.Base64Jpeg));
                    }

                    userContent.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = statePrompt
                    });
                }

                history.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = userContent
                });

                // 3. Call Anthropic Messages API (append-only + server-side context editing + configured effort)
                var response = await _claudeClient.SendTurnAsync(
                    apiKey,
                    _settings.Model,
                    history,
                    activeScaleMap.TargetWidth,
                    activeScaleMap.TargetHeight,
                    _settings.Effort,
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

                bool isTruncatedWithoutTools = response.ToolCalls.Count == 0
                    && response.StopReason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase);

                // Never replay partial/unsigned thinking blocks from a max_tokens truncation with no tool call.
                if (!isTruncatedWithoutTools && response.RawAssistantContent.Count > 0)
                {
                    history.Add(new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = response.RawAssistantContent
                    });
                }

                if (response.ToolCalls.Count == 0)
                {
                    if (response.StopReason.Equals("refusal", StringComparison.OrdinalIgnoreCase))
                    {
                        string reason = response.TextBlocks.Count > 0
                            ? string.Join(" ", response.TextBlocks)
                            : "Model declined the request.";
                        Log($"Refused by model (stop_reason=refusal): {Truncate(reason, 220)}");
                        _overlay.ShowToast("Declined by Model", Truncate(reason, 200), OverlayAccent.DryRun, durationMs: 5000);
                        EmitState(AgentRunState.Stopped, dryRun);
                        return;
                    }

                    if (isTruncatedWithoutTools)
                    {
                        consecutiveTruncations++;
                        if (consecutiveTruncations <= 2 && turn < totalTurnBudget)
                        {
                            Log($"Model response hit max_tokens before emitting an action (retry {consecutiveTruncations}/2)...");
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

                // 5. Execute each tool call
                bool taskDone = false;
                foreach (var toolCall in response.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var outcome = await ExecuteToolCallAsync(
                        toolCall,
                        activeScaleMap,
                        uiContext,
                        dryRun,
                        cancellationToken);

                    if (outcome.FocusedWindowHandle != IntPtr.Zero)
                    {
                        activeTargetWindow = outcome.FocusedWindowHandle;
                    }

                    if (outcome.RequestFreshScreenshot)
                    {
                        forceNextScreenshot = true;
                    }

                    var trObj = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = toolCall.Id,
                        ["content"] = outcome.ResultText
                    };

                    if (outcome.IsError)
                    {
                        trObj["is_error"] = true;
                    }

                    pendingToolResults.Add(trObj);

                    if (outcome.IsDone)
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
            _resumablePreferredTargetWindow = activeTargetWindow;
            _resumableScaleMap = activeScaleMap;
            _resumableLastImageTurn = lastImageTurn;
            _completedTurnsSoFar = totalTurnBudget;

            Log($"Reached turn limit ({totalTurnBudget}). Click Continue to resume for {_settings.MaxTurns} more turns.");
            EmitState(AgentRunState.Idle, dryRun);
        }
        finally
        {
            _overlay.HideActionHud();
            Interlocked.Exchange(ref _runningFlag, 0);
        }
    }

    private sealed record ToolOutcome(
        string ResultText,
        bool IsError,
        bool IsDone,
        bool RequestFreshScreenshot = false,
        IntPtr FocusedWindowHandle = default);

    private async Task<ToolOutcome> ExecuteToolCallAsync(
        ClaudeToolCall call,
        ScreenScaleMap scaleMap,
        ForegroundUiContext uiContext,
        bool dryRun,
        CancellationToken ct)
    {
        try
        {
            string name = call.Name;
            var input = call.Input;
            int previewMs = Math.Clamp(_settings.OverlayPreviewDelayMs, 100, 1500);
            int glideMs = _settings.SmoothCursorGlide ? _settings.CursorGlideMs : 0;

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
                    _overlay.ShowActionHud($"{modPrefix}{name}: {label}", accent);
                    _overlay.ShowTargetHighlight(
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
                        return new ToolOutcome(BuildDryRunResult(modPrefix + name, mx, my), false, false);
                    }

                    // Gate clicking Send / Post / Reply buttons inside mail and chat apps.
                    if (name == "click" && SendGuardPolicy.IsSendButtonClick(uiContext, mx, my, out string sendBtnName))
                    {
                        var (clickAllowed, sendNote) = await CheckSendGuardAsync(
                            $"click \"{sendBtnName}\"",
                            $"Click button '{sendBtnName}' at ({mx}, {my})",
                            uiContext,
                            ct);
                        if (!clickAllowed)
                        {
                            return new ToolOutcome(sendNote, true, false, RequestFreshScreenshot: true);
                        }
                    }

                    Log($"{modPrefix}{name} \"{label}\" at ({mx}, {my}) -> physical ({px}, {py})");
                    if (glideMs > 0)
                    {
                        var (curX, curY) = InputService.GetCurrentCursorPhysicalPosition();
                        _overlay.ShowCursorTrail(curX, curY, px, py);
                    }

                    if (name == "double_click")
                    {
                        await _inputService.DoubleClickAsync(px, py, ct, glideMs);
                    }
                    else if (name == "right_click")
                    {
                        await _inputService.RightClickAsync(px, py, ct, glideMs);
                    }
                    else
                    {
                        await _inputService.LeftClickAsync(px, py, ct, modifiers, glideMs);
                    }

                    // Start settle timer strictly AFTER the click so hover tooltips during cursor glide do not pollute it.
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 400, ct);
                    return new ToolOutcome($"Executed {modPrefix}{name} at ({mx}, {my}) [physical ({px}, {py})]. UI settled (residual diff {settleDiff:P2}).", false, false, RequestFreshScreenshot: true);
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
                    _overlay.ShowBoundingBox(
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
                        return new ToolOutcome($"Dry Run (Overlay Only) active: previewed drag from ({sx}, {sy}) to ({ex}, {ey}) without injecting mouse input.", false, false);
                    }

                    Log($"Dragging \"{label}\" from ({sx}, {sy}) to ({ex}, {ey})");
                    await _inputService.DragAsync(psx, psy, pex, pey, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 400, ct);
                    return new ToolOutcome($"Dragged from ({sx}, {sy}) to ({ex}, {ey}). UI settled (residual diff {settleDiff:P2}).", false, false, RequestFreshScreenshot: true);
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
                        _overlay.ShowTargetHighlight(
                            px,
                            py,
                            dryRun ? $"[DRY] {label}" : label,
                            dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                            durationMs: dryRun ? 1300 : previewMs + 600);

                        await Task.Delay(previewMs, ct);

                        if (!dryRun)
                        {
                            if (glideMs > 0)
                            {
                                var (curX, curY) = InputService.GetCurrentCursorPhysicalPosition();
                                _overlay.ShowCursorTrail(curX, curY, px, py);
                            }
                            await _inputService.LeftClickAsync(px, py, ct, glideMs: glideMs);
                            await Task.Delay(80, ct);
                        }
                    }

                    if (dryRun)
                    {
                        string where = mx.HasValue && my.HasValue ? $" after clicking ({mx}, {my})" : string.Empty;
                        Log($"[DRY RUN] Would type \"{Truncate(text, 40)}\"{where} (press_enter={pressEnter})");
                        await Task.Delay(250, ct);
                        return new ToolOutcome($"Dry Run (Overlay Only) active: previewed typing \"{Truncate(text, 40)}\" without injecting keystrokes. Screen did not change.", false, false);
                    }

                    // Gate embedded newlines in messaging contexts before typing because TypeTextAsync maps \n/\r to Return.
                    if (SendGuardPolicy.TextContainsLineBreak(text))
                    {
                        var (newlineAllowed, sendNote) = await CheckSendGuardAsync(
                            "Enter (newline in text)",
                            $"Type text with newline: \"{Truncate(text.Replace('\r', ' ').Replace('\n', ' '), 120)}\"",
                            uiContext,
                            ct);
                        if (!newlineAllowed)
                        {
                            return new ToolOutcome(sendNote, true, false, RequestFreshScreenshot: true);
                        }
                    }

                    Log($"Typing \"{Truncate(text, 45)}\" (press_enter={pressEnter})");
                    _overlay.ShowActionHud($"Typing \"{Truncate(text, 36)}\"", OverlayAccent.TypeOrKey);
                    await _inputService.TypeTextAsync(text, ct);
                    if (pressEnter)
                    {
                        var (enterAllowed, sendNote) = await CheckSendGuardAsync("Enter", $"Type \"{Truncate(text, 120)}\" + Enter", uiContext, ct);
                        if (!enterAllowed)
                        {
                            return new ToolOutcome($"Typed text into field, but {sendNote}", true, false, RequestFreshScreenshot: true);
                        }

                        await Task.Delay(40, ct);
                        await _inputService.PressKeyAsync("Enter", ct);
                    }

                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(160, _settings.SettleDelayMs + 350, ct);
                    return new ToolOutcome($"Typed {text.Length} characters (press_enter={pressEnter}). UI settled (residual diff {settleDiff:P2}).", false, false, RequestFreshScreenshot: true);
                }

                case "press_key":
                {
                    string key = GetOptionalString(input, "key") ?? string.Empty;
                    EmitState(AgentRunState.Typing, dryRun);
                    _overlay.ShowActionHud($"Key: {key}", OverlayAccent.TypeOrKey);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would press key \"{key}\"");
                        await Task.Delay(250, ct);
                        return new ToolOutcome($"Dry Run (Overlay Only) active: skipped injecting key '{key}'. Screen did not change.", false, false);
                    }

                    if (SendGuardPolicy.IsSendKeyCombo(key))
                    {
                        var (enterAllowed, sendNote) = await CheckSendGuardAsync(key, $"Press key '{key}'", uiContext, ct);
                        if (!enterAllowed)
                        {
                            return new ToolOutcome(sendNote, true, false, RequestFreshScreenshot: true);
                        }
                    }

                    Log($"Pressing key \"{key}\"");
                    await _inputService.PressKeyAsync(key, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(160, _settings.SettleDelayMs + 350, ct);
                    return new ToolOutcome($"Pressed key '{key}'. UI settled (residual diff {settleDiff:P2}).", false, false, RequestFreshScreenshot: true);
                }

                case "scroll":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    string direction = GetOptionalString(input, "direction") ?? "down";
                    int amount = GetOptionalInt(input, "amount") ?? 3;
                    var (px, py) = scaleMap.ModelToPhysical(mx, my);

                    EmitState(AgentRunState.Scrolling, dryRun);
                    _overlay.ShowTargetHighlight(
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
                        return new ToolOutcome(BuildDryRunResult("scroll", mx, my), false, false);
                    }

                    Log($"Scrolling {direction} ×{amount} at ({mx}, {my})");
                    await _inputService.ScrollAsync(px, py, direction, amount, ct);
                    double settleDiff = await _screenCapture.WaitForUiSettleAsync(180, _settings.SettleDelayMs + 350, ct);
                    return new ToolOutcome($"Scrolled {direction} by {amount} notches at ({mx}, {my}). UI settled (residual diff {settleDiff:P2}).", false, false, RequestFreshScreenshot: true);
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
                        _overlay.ShowBoundingBox(px, py, pw, ph, label, OverlayAccent.Annotation, durationMs);
                        Log($"Annotated box \"{label}\" at ({mx}, {my}, {mw}×{mh})");
                    }
                    else
                    {
                        _overlay.ShowTargetHighlight(px, py, label, OverlayAccent.Annotation, durationMs);
                        Log($"Annotated target \"{label}\" at ({mx}, {my})");
                    }

                    await Task.Delay(Math.Min(durationMs, 450), ct);
                    return new ToolOutcome($"Drew overlay annotation '{label}' at ({mx}, {my}) for {durationMs}ms.", false, false);
                }

                case "focus_window":
                {
                    string query = GetOptionalString(input, "query") ?? string.Empty;
                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlay.ShowActionHud($"Focusing \"{query}\"...", OverlayAccent.Click);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would focus window matching \"{query}\"");
                        return new ToolOutcome($"Dry Run (Overlay Only) active: skipped focusing window '{query}'.", false, false);
                    }

                    var focusRes = await _windowFocus.FocusWindowAsync(query, ct);
                    Log($"focus_window(\"{query}\"): {focusRes.Message}");
                    return new ToolOutcome(
                        focusRes.Message,
                        IsError: !focusRes.Success,
                        IsDone: false,
                        RequestFreshScreenshot: focusRes.Success,
                        FocusedWindowHandle: focusRes.Success ? focusRes.Handle : IntPtr.Zero);
                }

                case "screenshot":
                {
                    string reason = GetOptionalString(input, "reason") ?? "Fresh frame requested";
                    _overlay.ShowActionHud($"Capturing fresh view...", OverlayAccent.Annotation);
                    Log($"Fresh screenshot requested ({reason}).");
                    return new ToolOutcome("Capturing fresh screenshot.", false, false, RequestFreshScreenshot: true);
                }

                case "query_powershell":
                {
                    string command = GetOptionalString(input, "command") ?? string.Empty;
                    string reason = GetOptionalString(input, "reason") ?? "Read-only PowerShell query";
                    int timeoutSec = Math.Clamp(GetOptionalInt(input, "timeout_seconds") ?? 15, 5, 45);

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud($"Query: {reason}", OverlayAccent.Annotation);
                    Log($"PowerShell query ({reason}): {Truncate(command.Replace('\r', ' ').Replace('\n', ' '), 120)}");

                    var exec = await PowerShellSafety.ExecuteValidatedQueryAsync(
                        command,
                        timeoutSec,
                        _settings.PowerShellMaxOutputChars,
                        ct);

                    string statusNote = exec.RejectedByPolicy
                        ? "Rejected by read-only AST policy."
                        : exec.TimedOut
                            ? $"Timed out after {timeoutSec}s."
                            : $"ExitCode={exec.ExitCode}.";

                    Log($"PowerShell query finished ({statusNote} {exec.Output.Length} chars).");
                    bool isErr = exec.RejectedByPolicy || exec.TimedOut || exec.ExitCode != 0;
                    string body = string.IsNullOrWhiteSpace(exec.Output) ? $"{statusNote} (no output)" : $"{statusNote}\n{exec.Output}";
                    return new ToolOutcome(body, isErr, false);
                }

                case "recycle_files":
                {
                    var paths = GetOptionalStringList(input, "paths") ?? new List<string>();
                    string reason = GetOptionalString(input, "reason") ?? "Recycle files";
                    if (paths.Count == 0)
                    {
                        return new ToolOutcome("No paths provided to recycle_files.", true, false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud($"Recycling {paths.Count} item(s): {reason}", OverlayAccent.Annotation);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would recycle {paths.Count} item(s) ({reason}): {Truncate(string.Join(", ", paths), 120)}");
                        return new ToolOutcome($"Dry Run (Overlay Only) active: would move {paths.Count} item(s) to the Recycle Bin.", false, false);
                    }

                    Log($"Recycling {paths.Count} item(s) ({reason})...");
                    var res = await Task.Run(() => PowerShellSafety.RecyclePaths(paths), ct);
                    Log($"Recycled {res.Recycled.Count}, rejected {res.Rejected.Count}, failed {res.Failed.Count}.");

                    var lines = new List<string>
                    {
                        $"Moved {res.Recycled.Count} item(s) to the Windows Recycle Bin."
                    };
                    if (res.Recycled.Count > 0)
                    {
                        lines.Add("Recycled:\n" + string.Join("\n", res.Recycled));
                    }
                    if (res.Rejected.Count > 0)
                    {
                        lines.Add("Rejected by safety policy:\n" + string.Join("\n", res.Rejected));
                    }
                    if (res.Failed.Count > 0)
                    {
                        lines.Add("Failed:\n" + string.Join("\n", res.Failed));
                    }

                    bool isErr = res.Recycled.Count == 0 && (res.Rejected.Count > 0 || res.Failed.Count > 0);
                    return new ToolOutcome(string.Join("\n", lines), isErr, false);
                }

                case "run_powershell_mutate":
                {
                    string command = GetOptionalString(input, "command") ?? string.Empty;
                    string reason = GetOptionalString(input, "reason") ?? "Mutating PowerShell command";
                    var targetPaths = GetOptionalStringList(input, "target_paths") ?? new List<string>();
                    bool reversible = GetOptionalBool(input, "reversible") ?? false;
                    int timeoutSec = Math.Clamp(GetOptionalInt(input, "timeout_seconds") ?? 15, 5, 45);

                    if (string.IsNullOrWhiteSpace(command))
                    {
                        return new ToolOutcome("PowerShell command was empty.", true, false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud($"Awaiting approval: {reason}", OverlayAccent.DryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would request approval & run mutating PowerShell ({reason}): {Truncate(command.Replace('\n', ' '), 120)}");
                        return new ToolOutcome($"Dry Run (Overlay Only) active: skipped mutating PowerShell command ({reason}).", false, false);
                    }

                    if (_approvalService is null)
                    {
                        Log($"Denied mutating PowerShell ({reason}): no interactive approval service configured.");
                        return new ToolOutcome("Action denied: interactive approval service is not available.", true, false);
                    }

                    Log($"Awaiting user approval for mutating PowerShell ({reason})...");
                    var decision = await _approvalService.RequestApprovalAsync(
                        new ApprovalRequest(
                            Title: "Approve PowerShell Mutation",
                            RawCommand: command,
                            Reason: reason,
                            TargetPaths: targetPaths,
                            IsReversible: reversible,
                            TimeoutSeconds: _settings.ApprovalTimeoutSeconds),
                        ct);

                    if (!decision.Approved)
                    {
                        Log($"Mutating PowerShell DENIED ({decision.Source}).");
                        return new ToolOutcome($"User denied the mutating PowerShell command ({decision.Source}). Do not retry without changing approach or asking.", true, false);
                    }

                    _overlay.ShowActionHud($"Running script: {reason}", OverlayAccent.Annotation);
                    Log($"Mutating PowerShell APPROVED ({decision.Source}). Executing...");
                    var exec = await PowerShellSafety.ExecuteApprovedMutateAsync(
                        command,
                        timeoutSec,
                        _settings.PowerShellMaxOutputChars,
                        ct);

                    string statusNote = exec.TimedOut ? $"Timed out after {timeoutSec}s." : $"ExitCode={exec.ExitCode}.";
                    Log($"Mutating PowerShell finished ({statusNote} {exec.Output.Length} chars).");
                    bool isErr = exec.TimedOut || exec.ExitCode != 0;
                    string body = string.IsNullOrWhiteSpace(exec.Output) ? $"{statusNote} (no output)" : $"{statusNote}\n{exec.Output}";
                    return new ToolOutcome(body, isErr, false);
                }

                case "wait":
                {
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1000, 200, 5000);
                    string reason = GetOptionalString(input, "reason") ?? "UI update";
                    EmitState(AgentRunState.Waiting, dryRun);
                    _overlay.ShowActionHud($"Waiting: {reason}", OverlayAccent.Annotation);
                    Log($"Waiting {durationMs}ms ({reason})");
                    await Task.Delay(durationMs, ct);
                    return new ToolOutcome($"Waited {durationMs}ms.", false, false);
                }

                case "done":
                {
                    string summary = GetOptionalString(input, "summary") ?? "Task complete.";
                    Log($"Done: {summary}");
                    _overlay.HideActionHud();
                    _overlay.ShowToast(
                        dryRun ? "Dry Run Complete" : "Done",
                        summary,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                        durationMs: 5000);
                    return new ToolOutcome(summary, false, true);
                }

                default:
                    Log($"Unknown tool call '{name}'.");
                    return new ToolOutcome($"Unsupported tool '{name}'.", true, false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Tool '{call.Name}' failed: {ex.Message}");
            return new ToolOutcome($"Tool execution error: {ex.Message}", true, false);
        }
    }

    private async Task<(bool Allowed, string Note)> CheckSendGuardAsync(
        string keyCombo,
        string actionDescription,
        ForegroundUiContext uiContext,
        CancellationToken ct)
    {
        if (!_settings.GateMessagingSend)
        {
            return (true, string.Empty);
        }

        // Check both the turn's UIA context and the live foreground window (in case a prior tool focused a chat/mail app).
        bool isMessaging = SendGuardPolicy.IsMessagingContext(uiContext.ProcessName, uiContext.WindowTitle, out string matchedContext);
        if (!isMessaging)
        {
            var (liveProc, liveTitle) = QueryLiveForegroundProcessAndTitle();
            isMessaging = SendGuardPolicy.IsMessagingContext(liveProc, liveTitle, out matchedContext);
        }

        if (!isMessaging)
        {
            return (true, string.Empty);
        }

        if (_approvalService is null)
        {
            Log($"Send guard denied '{keyCombo}' in {matchedContext}: no approval service configured.");
            return (false, $"Send guard blocked '{keyCombo}' in {matchedContext} because interactive approval is unavailable.");
        }

        _overlay.ShowActionHud($"Approve send in {Truncate(matchedContext, 40)}?", OverlayAccent.DryRun);
        Log($"Send guard triggered for '{keyCombo}' in {matchedContext}; awaiting user approval...");

        var decision = await _approvalService.RequestApprovalAsync(
            new ApprovalRequest(
                Title: "Approve Message / Email Send",
                RawCommand: $"{actionDescription}\nTarget app: {matchedContext}",
                Reason: $"Sending via '{keyCombo}' inside a mail or chat application.",
                TargetPaths: [matchedContext],
                IsReversible: false,
                TimeoutSeconds: _settings.ApprovalTimeoutSeconds),
            ct);

        if (!decision.Approved)
        {
            Log($"Send guard DENIED '{keyCombo}' in {matchedContext} ({decision.Source}).");
            return (false, $"User denied pressing '{keyCombo}' to send inside {matchedContext} ({decision.Source}). Leave it as a draft or ask the user.");
        }

        Log($"Send guard APPROVED '{keyCombo}' in {matchedContext} ({decision.Source}).");
        return (true, string.Empty);
    }

    private static (string ProcessName, string WindowTitle) QueryLiveForegroundProcessAndTitle()
    {
        try
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return (string.Empty, string.Empty);
            }

            string title = NativeMethods.GetWindowTitle(fg);
            NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return (string.Empty, title);
            }

            using var proc = Process.GetProcessById((int)pid);
            return (proc.ProcessName, title);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static void AttachObservationToToolResult(JsonObject toolResultObj, string observationText, string? base64Jpeg)
    {
        string existingText = toolResultObj["content"]?.GetValue<string>() ?? string.Empty;
        var contentArr = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = string.IsNullOrWhiteSpace(existingText)
                    ? observationText
                    : $"{existingText}\n\n{observationText}"
            }
        };

        if (!string.IsNullOrEmpty(base64Jpeg))
        {
            contentArr.Add(BuildImageBlock(base64Jpeg));
        }

        toolResultObj["content"] = contentArr;
    }

    private static JsonObject BuildImageBlock(string base64Jpeg) =>
        new()
        {
            ["type"] = "image",
            ["source"] = new JsonObject
            {
                ["type"] = "base64",
                ["media_type"] = "image/jpeg",
                ["data"] = base64Jpeg
            }
        };

    private static string BuildTurnContextText(
        string instruction,
        int turn,
        int maxTurns,
        bool dryRun,
        ScreenCaptureFrame frame,
        ForegroundUiContext uiContext,
        bool includeImage,
        int lastImageTurn)
    {
        string modeNote = dryRun
            ? "MODE: Dry Run (Overlay Only) is ENABLED. Your tool calls will draw visual highlights on the user's screen without injecting OS clicks/keys. Preview the target action(s) clearly and call done once you have shown where to act.\n"
            : string.Empty;

        string diffNote = !includeImage
            ? $"Screenshot omitted: screen unchanged since turn {lastImageTurn} (diff {frame.DiffFromPrevious:P2}). Call screenshot if you need a fresh image."
            : turn == 1
                ? "Initial frame."
                : frame.DiffFromPrevious < 0.002
                    ? $"Frame change since previous image: {frame.DiffFromPrevious:P2} (screen appears unchanged)."
                    : $"Frame change since previous image: {frame.DiffFromPrevious:P2}.";

        string dims = $"{frame.ScaleMap.TargetWidth}x{frame.ScaleMap.TargetHeight}";
        return $"""
            User instruction: {instruction}
            Turn: {turn}/{maxTurns}
            {modeNote}Screenshot coordinate space: {dims} (physical monitor {frame.ScaleMap.PhysicalWidth}x{frame.ScaleMap.PhysicalHeight}).
            {diffNote}
            Foreground window UI Automation snapshot (scaled to {dims}):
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

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLen
            ? value
            : value[..(maxLen - 3)] + "...";
}
