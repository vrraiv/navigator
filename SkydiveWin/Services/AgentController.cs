using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Orchestrates the precision-hardened desktop loop:
/// aspect-safe capture + seeded UIA snapshot -> single-action Claude turn ->
/// user-input/UIPI/HWND/occlusion/drift guards -> verified-focus typing & Smart Zoom 1:1 confirmation.
/// </summary>
public sealed class AgentController : IAgentController
{
    private readonly record struct ActiveZoomRegion(
        int CreatedOnTurn,
        int ModelLeft,
        int ModelTop,
        int ModelRight,
        int ModelBottom,
        ScreenCaptureFrame ZoomFrame)
    {
        public bool ContainsModelPoint(int mx, int my, int currentTurn) =>
            currentTurn <= CreatedOnTurn + 1
            && mx >= ModelLeft - 4 && mx <= ModelRight + 4
            && my >= ModelTop - 4 && my <= ModelBottom + 4;
    }

    private readonly record struct WindowZOrderEntry(
        IntPtr RootHwnd,
        uint ProcessId,
        NativeMethods.RECT Rect);

    private sealed record ToolExecutionOutcome(
        JsonNode ContentNode,
        bool IsError,
        bool IsDone,
        bool MutatedOrInvalidatedScreen);

    private readonly AppSettings _settings;
    private readonly ScreenCaptureService _screenCapture;
    private readonly UiAutomationService _uiAutomation;
    private readonly InputService _inputService;
    private readonly OverlayWindow _overlayWindow;
    private readonly ClaudeAgentClient _claudeClient;
    private readonly Func<string?> _apiKeyProvider;
    private readonly Func<int, int, Task<bool>>? _evadeSelfWindowAsync;
    private readonly bool _selfElevated;

    private TokenUsageSnapshot _sessionUsage = TokenUsageSnapshot.Zero;
    private int _runningFlag;
    private ActiveZoomRegion? _activeZoom;
    private (int Px, int Py, int Count) _motionAbortTracker;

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
        Func<string?>? apiKeyProvider = null,
        Func<int, int, Task<bool>>? evadeSelfWindowAsync = null)
    {
        _settings = settings;
        _screenCapture = screenCapture;
        _uiAutomation = uiAutomation;
        _inputService = inputService;
        _overlayWindow = overlayWindow;
        _claudeClient = claudeClient;
        _apiKeyProvider = apiKeyProvider ?? AppSettings.ResolveAnthropicApiKey;
        _evadeSelfWindowAsync = evadeSelfWindowAsync;
        _selfElevated = NativeMethods.IsProcessElevated((uint)Environment.ProcessId) == true;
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
        _activeZoom = null;
        _motionAbortTracker = default;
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

                // 1. Capture native + aspect-safe model screenshot alongside Z-order window map and seeded UIA snapshot
                var frame = await Task.Run(() => _screenCapture.CapturePrimaryMonitor(updateBaseline: true), cancellationToken);
                var zOrderAtDecision = CaptureTopLevelWindowZOrder();
                var uiContext = await _uiAutomation.ExtractForegroundContextAsync(
                    frame.ScaleMap,
                    preferredTargetWindow,
                    cancellationToken);

                IntPtr decisionRootHwnd = NativeMethods.GetRootWindow(uiContext.TargetWindowHandle);

                string windowDesc = string.IsNullOrWhiteSpace(uiContext.WindowTitle)
                    ? (string.IsNullOrWhiteSpace(uiContext.ProcessName) ? "Desktop" : uiContext.ProcessName)
                    : uiContext.WindowTitle;

                string focusShort = uiContext.Focused is not null
                    ? $" · Focus: {Truncate(uiContext.Focused.FormatShort(), 36)}"
                    : string.Empty;

                Log($"Turn {turn}/{totalTurnBudget} · {frame.ScaleMap.PhysicalWidth}×{frame.ScaleMap.PhysicalHeight} -> " +
                    $"{frame.ScaleMap.TargetWidth}×{frame.ScaleMap.TargetHeight} (diff {frame.DiffFromPrevious:P1}) · " +
                    $"Snap #{uiContext.SnapshotId}: {uiContext.Elements.Count} controls in \"{Truncate(windowDesc, 32)}\"{focusShort}");

                // 2. Build user turn blocks: tool_result blocks FIRST, then current screenshot, turn header, and prunable UIA block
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

                userContent.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = BuildTurnHeaderText(instruction, turn, totalTurnBudget, dryRun, frame)
                });

                // Dedicated UIA snapshot block prefixed with UiaSnapshotBlockPrefix so ClaudeAgentClient prunes older turns cleanly
                userContent.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"{ClaudeAgentClient.UiaSnapshotBlockPrefix}{uiContext.SnapshotId} — scaled to {frame.ScaleMap.TargetWidth}x{frame.ScaleMap.TargetHeight}]\n{uiContext.ToCompactJson()}"
                });

                history.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = userContent
                });

                // Record user hardware input baseline immediately before inference (zero SendInput occurs during API call)
                uint preInferenceInputTick = NativeMethods.GetLastInputTick();
                NativeMethods.GetCursorPos(out var preInferenceCursor);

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

                // 5. Execute tool call(s) — answering every tool_use_id even if subsequent queued calls are skipped
                bool taskDone = false;
                bool skipRemainingInTurn = false;

                foreach (var toolCall in response.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (skipRemainingInTurn)
                    {
                        pendingToolResults.Add(new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = toolCall.Id,
                            ["is_error"] = true,
                            ["content"] = "Skipped: an earlier action in this turn changed or invalidated the screen state. Re-observe the fresh screenshot and current UIA snapshotId."
                        });
                        continue;
                    }

                    var outcome = await ExecuteToolCallAsync(
                        toolCall,
                        turn,
                        frame,
                        uiContext,
                        decisionRootHwnd,
                        zOrderAtDecision,
                        preInferenceInputTick,
                        preInferenceCursor,
                        dryRun,
                        cancellationToken);

                    var trObj = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = toolCall.Id,
                        ["content"] = outcome.ContentNode
                    };

                    if (outcome.IsError)
                    {
                        trObj["is_error"] = true;
                    }

                    pendingToolResults.Add(trObj);

                    if (outcome.IsDone)
                    {
                        taskDone = true;
                        skipRemainingInTurn = true;
                    }
                    else if (outcome.MutatedOrInvalidatedScreen || outcome.IsError)
                    {
                        // Never execute a second action blindly on a frame that the first action just mutated.
                        skipRemainingInTurn = true;
                    }
                }

                if (taskDone)
                {
                    EmitState(AgentRunState.Idle, dryRun);
                    return;
                }
            }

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

    private async Task<ToolExecutionOutcome> ExecuteToolCallAsync(
        ClaudeToolCall call,
        int turn,
        ScreenCaptureFrame decisionFrame,
        ForegroundUiContext uiContext,
        IntPtr decisionRootHwnd,
        IReadOnlyList<WindowZOrderEntry> zOrderAtDecision,
        uint preInferenceInputTick,
        NativeMethods.POINT preInferenceCursor,
        bool dryRun,
        CancellationToken ct)
    {
        try
        {
            string name = call.Name;
            var input = call.Input;
            var scaleMap = decisionFrame.ScaleMap;
            int previewMs = Math.Clamp(_settings.OverlayPreviewDelayMs, 100, 1500);

            // Check if the human user physically moved the mouse significantly while Claude was thinking
            if (!dryRun && IsPhysicalInputTool(name) && DidUserMoveMouseDuringInference(preInferenceInputTick, preInferenceCursor))
            {
                Log("Paused action: detected user mouse movement during planning. Re-observing screen.");
                return TextOutcome(
                    "Action skipped safely because the user moved the mouse while planning. Observe the updated screen before continuing.",
                    isError: true,
                    isDone: false,
                    mutated: true);
            }

            // Check Windows UIPI elevation mismatch before attempting OS input injection
            if (!dryRun && IsPhysicalInputTool(name) && IsBlockedByUipi(decisionRootHwnd, out string uipiMessage))
            {
                Log($"Blocked by Windows UIPI: {uipiMessage}");
                return TextOutcome(uipiMessage, isError: true, isDone: false, mutated: false);
            }

            switch (name)
            {
                case "click_element":
                {
                    int elementId = GetRequiredInt(input, "element_id");
                    int snapshotId = GetOptionalInt(input, "snapshot_id") ?? uiContext.SnapshotId;
                    string button = (GetOptionalString(input, "button") ?? "left").Trim().ToLowerInvariant();
                    var modifiers = button == "left" ? GetOptionalStringList(input, "modifiers") : null;
                    string modPrefix = modifiers is { Count: > 0 } ? string.Join("+", modifiers) + "+" : string.Empty;

                    var resolved = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!resolved.Success || resolved.IsOccluded)
                    {
                        Log($"click_element #{elementId} aborted: {resolved.ErrorOrOcclusionReason}");
                        return TextOutcome(resolved.ErrorOrOcclusionReason, isError: true, isDone: false, mutated: true);
                    }

                    OverlayAccent accent = dryRun ? OverlayAccent.DryRun : AccentForButton(button);
                    string badge = $"#{elementId} {resolved.ElementLabel}";

                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlayWindow.ShowTargetHighlight(
                        resolved.PhysicalClickX,
                        resolved.PhysicalClickY,
                        dryRun ? $"[DRY] {modPrefix}{badge}" : $"{modPrefix}{badge}",
                        accent,
                        durationMs: dryRun ? 1300 : previewMs + 550);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        var (mx, my) = scaleMap.PhysicalToModelPoint(resolved.PhysicalClickX, resolved.PhysicalClickY);
                        Log($"[DRY RUN] Would {modPrefix}{button}-click element #{elementId} \"{resolved.ElementLabel}\" at live physical ({resolved.PhysicalClickX}, {resolved.PhysicalClickY})");
                        await Task.Delay(220, ct);
                        return TextOutcome(
                            BuildDryRunResult($"click_element #{elementId} (\"{resolved.ElementLabel}\")", (int)Math.Round(mx), (int)Math.Round(my)),
                            isError: false, isDone: false, mutated: false);
                    }

                    // Re-verify live position after the 300ms preview so mid-animation shifts are caught before SendInput
                    var postPreview = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!postPreview.Success || postPreview.IsOccluded)
                    {
                        Log($"click_element #{elementId} aborted after preview: {postPreview.ErrorOrOcclusionReason}");
                        return TextOutcome(postPreview.ErrorOrOcclusionReason, isError: true, isDone: false, mutated: true);
                    }

                    if (Math.Abs(postPreview.PhysicalClickX - resolved.PhysicalClickX) > 22
                        || Math.Abs(postPreview.PhysicalClickY - resolved.PhysicalClickY) > 22)
                    {
                        Log($"click_element #{elementId} aborted: element was still moving during preview.");
                        await _screenCapture.WaitForUiSettleDetailedAsync(150, 900, ct);
                        return TextOutcome(
                            $"Element #{elementId} (\"{resolved.ElementLabel}\") moved while preparing to click. Click aborted safely; re-aim on the settled frame.",
                            isError: true, isDone: false, mutated: true);
                    }

                    if (!dryRun && _evadeSelfWindowAsync is not null)
                    {
                        await _evadeSelfWindowAsync(postPreview.PhysicalClickX, postPreview.PhysicalClickY);
                    }

                    if (HitsSelfProcessWindow(postPreview.PhysicalClickX, postPreview.PhysicalClickY))
                    {
                        return TextOutcome(
                            $"Click aborted: target ({postPreview.PhysicalClickX}, {postPreview.PhysicalClickY}) is covered by Navigator's own control window.",
                            isError: true, isDone: false, mutated: false);
                    }

                    _inputService.ReleaseCommonModifiers();
                    Log($"{modPrefix}{button}-click element #{elementId} \"{resolved.ElementLabel}\" at live physical ({postPreview.PhysicalClickX}, {postPreview.PhysicalClickY})");
                    await DispatchMouseClickAsync(button, postPreview.PhysicalClickX, postPreview.PhysicalClickY, modifiers, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Clicked element #{elementId} (\"{resolved.ElementLabel}\") at live physical ({postPreview.PhysicalClickX}, {postPreview.PhysicalClickY}). {telemetry}",
                        isError: false, isDone: false, mutated: true);
                }

                case "type_into_element":
                {
                    int elementId = GetRequiredInt(input, "element_id");
                    int snapshotId = GetOptionalInt(input, "snapshot_id") ?? uiContext.SnapshotId;
                    string text = GetOptionalString(input, "text") ?? string.Empty;
                    string mode = (GetOptionalString(input, "mode") ?? "append").Trim().ToLowerInvariant();
                    string commit = ResolveCommitKey(input);

                    var resolved = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!resolved.Success || resolved.IsOccluded)
                    {
                        Log($"type_into_element #{elementId} aborted before click: {resolved.ErrorOrOcclusionReason}");
                        return TextOutcome(
                            $"{resolved.ErrorOrOcclusionReason} Zero characters were typed.",
                            isError: true, isDone: false, mutated: true);
                    }

                    string badge = $"Type -> #{elementId} {Truncate(resolved.ElementLabel, 22)}";
                    EmitState(AgentRunState.Typing, dryRun);
                    _overlayWindow.ShowTargetHighlight(
                        resolved.PhysicalClickX,
                        resolved.PhysicalClickY,
                        dryRun ? $"[DRY] {badge}" : badge,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                        durationMs: dryRun ? 1300 : previewMs + 600);

                    await Task.Delay(previewMs, ct);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would focus #{elementId} \"{resolved.ElementLabel}\" and type \"{Truncate(text, 36)}\" (mode={mode}, commit={commit})");
                        await Task.Delay(220, ct);
                        return TextOutcome(
                            $"Dry Run (Overlay Only) active: previewed type_into_element #{elementId} (\"{resolved.ElementLabel}\") without injecting input.",
                            isError: false, isDone: false, mutated: false);
                    }

                    var postPreview = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!postPreview.Success || postPreview.IsOccluded)
                    {
                        Log($"type_into_element #{elementId} aborted after preview: {postPreview.ErrorOrOcclusionReason}");
                        return TextOutcome($"{postPreview.ErrorOrOcclusionReason} Zero characters were typed.", isError: true, isDone: false, mutated: true);
                    }

                    if (Math.Abs(postPreview.PhysicalClickX - resolved.PhysicalClickX) > 22
                        || Math.Abs(postPreview.PhysicalClickY - resolved.PhysicalClickY) > 22)
                    {
                        Log($"type_into_element #{elementId} aborted: target moved during preview.");
                        return TextOutcome(
                            $"Target #{elementId} (\"{resolved.ElementLabel}\") moved while preparing to focus. Zero characters were typed; re-observe settled frame.",
                            isError: true, isDone: false, mutated: true);
                    }

                    // 1. Physical click to focus target element (evading Navigator's own capture-excluded bar if overlapping)
                    if (_evadeSelfWindowAsync is not null)
                    {
                        await _evadeSelfWindowAsync(postPreview.PhysicalClickX, postPreview.PhysicalClickY);
                    }

                    if (HitsSelfProcessWindow(postPreview.PhysicalClickX, postPreview.PhysicalClickY))
                    {
                        return TextOutcome(
                            $"Focus click aborted: target ({postPreview.PhysicalClickX}, {postPreview.PhysicalClickY}) is covered by Navigator's own control window. Zero characters were typed.",
                            isError: true, isDone: false, mutated: false);
                    }

                    _inputService.ReleaseCommonModifiers();
                    await _inputService.LeftClickAsync(postPreview.PhysicalClickX, postPreview.PhysicalClickY, ct);

                    // 2. Poll UIA focus up to 520ms — send ZERO keystrokes if focus remained in another field (e.g. "To" instead of "Subject")!
                    var focusCheck = await _uiAutomation.VerifyFocusAfterClickAsync(
                        snapshotId,
                        elementId,
                        postPreview.LivePhysicalBounds,
                        maxPollMs: 520,
                        ct);

                    if (!focusCheck.Verified)
                    {
                        Log($"Focus gate blocked typing into #{elementId} \"{resolved.ElementLabel}\": {focusCheck.Reason}");
                        var abortSettle = await _screenCapture.WaitForUiSettleDetailedAsync(150, 800, ct);
                        string abortTelemetry = await FormatPostActionTelemetryAsync(abortSettle, ct);
                        return TextOutcome(
                            $"Focus verification failed after clicking #{elementId} (\"{resolved.ElementLabel}\"): {focusCheck.Reason} ZERO characters were typed so the wrong field was not modified. (If an autocomplete popup or chip needs committing first, use press_key 'Tab', 'Enter', or 'Escape'). {abortTelemetry}",
                            isError: true, isDone: false, mutated: true);
                    }

                    // 3. Optional clear after focus is verified
                    if (mode == "replace")
                    {
                        await _inputService.ClearFocusedFieldAsync(ct);
                    }

                    // 4. Type in chunks while verifying foreground window stays stable
                    IntPtr expectedRoot = NativeMethods.GetRootWindow(postPreview.TargetWindowHwnd);
                    Log($"Typing \"{Truncate(text, 42)}\" into verified #{elementId} \"{resolved.ElementLabel}\" (mode={mode}, commit={commit})");
                    var (typedChars, abortedMidType) = await _inputService.TypeTextChunkedAsync(
                        text,
                        ct,
                        verifyTargetStillActiveAsync: _ =>
                        {
                            if (expectedRoot == IntPtr.Zero)
                            {
                                return Task.FromResult(true);
                            }

                            IntPtr curFg = NativeMethods.GetRootWindow(NativeMethods.GetForegroundWindow());
                            return Task.FromResult(curFg == expectedRoot);
                        });

                    if (abortedMidType)
                    {
                        Log($"Aborted mid-typing after {typedChars}/{text.Length} chars: foreground window changed.");
                        return TextOutcome(
                            $"Foreground window changed mid-typing after {typedChars}/{text.Length} characters; stopped typing immediately.",
                            isError: true, isDone: false, mutated: true);
                    }

                    await Task.Delay(50, ct);
                    string? readback = await _uiAutomation.TryReadElementValueAsync(snapshotId, elementId, ct);

                    if (commit is "enter" or "tab")
                    {
                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync(commit == "enter" ? "Enter" : "Tab", ct);
                    }

                    _activeZoom = null;
                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    string readbackNote = !string.IsNullOrWhiteSpace(readback)
                        ? $" Value readback before commit: \"{Truncate(readback, 60)}\"."
                        : string.Empty;

                    return TextOutcome(
                        $"Focused and typed {typedChars} characters into #{elementId} (\"{resolved.ElementLabel}\", commit={commit}).{readbackNote} {telemetry}",
                        isError: false, isDone: false, mutated: true);
                }

                case "type_text":
                {
                    // Coordinate-free verified typing into the currently focused editable element
                    string text = GetOptionalString(input, "text") ?? string.Empty;
                    string? expectedFocus = GetOptionalString(input, "expected_focus");
                    string commit = ResolveCommitKey(input);

                    EmitState(AgentRunState.Typing, dryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would type \"{Truncate(text, 40)}\" into current focus (expected={expectedFocus ?? "any"}, commit={commit})");
                        await Task.Delay(220, ct);
                        return TextOutcome(
                            $"Dry Run (Overlay Only) active: previewed type_text (\"{Truncate(text, 40)}\") without injecting keystrokes.",
                            isError: false, isDone: false, mutated: false);
                    }

                    var liveFocus = await _uiAutomation.QueryLiveFocusSummaryAsync(ct);
                    if (liveFocus is null)
                    {
                        // Fail closed whenever expected_focus was requested, or unless the active window is a console/terminal without UIA focus nodes
                        IntPtr fgNow = NativeMethods.GetForegroundWindow();
                        string fgCls = NativeMethods.GetWindowClassName(fgNow);
                        bool isRawConsoleWindow = fgCls is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS";

                        if (!string.IsNullOrWhiteSpace(expectedFocus) || !isRawConsoleWindow)
                        {
                            Log($"type_text blocked: UIA focus query returned null (foreground class='{fgCls}', expected='{expectedFocus ?? "editable"}').");
                            return TextOutcome(
                                $"Refused type_text: could not verify an editable focused control (foreground='{fgCls}'). Use type_into_element(element_id, snapshot_id, text) or click the input first. Zero characters were typed.",
                                isError: true, isDone: false, mutated: false);
                        }
                    }
                    else if (!liveFocus.IsEditable)
                    {
                        Log($"type_text blocked: current focus {liveFocus.FormatShort()} is not editable.");
                        return TextOutcome(
                            $"Refused type_text: currently focused element is {liveFocus.FormatShort()}, which is not an editable text control. Use type_into_element(element_id, snapshot_id, text) or press Tab to focus an input first. Zero characters were typed.",
                            isError: true, isDone: false, mutated: false);
                    }

                    if (!string.IsNullOrWhiteSpace(expectedFocus) && liveFocus is not null)
                    {
                        bool matchesExpected =
                            (!string.IsNullOrWhiteSpace(liveFocus.Name) && liveFocus.Name.Contains(expectedFocus, StringComparison.OrdinalIgnoreCase))
                            || liveFocus.ControlType.Contains(expectedFocus, StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrWhiteSpace(liveFocus.Role) && liveFocus.Role.Contains(expectedFocus, StringComparison.OrdinalIgnoreCase));

                        if (!matchesExpected && !string.IsNullOrWhiteSpace(liveFocus.Name))
                        {
                            Log($"type_text blocked: expected '{expectedFocus}' but focus is {liveFocus.FormatShort()}.");
                            return TextOutcome(
                                $"Refused type_text: expected focus matching \"{expectedFocus}\", but actual keyboard focus is {liveFocus.FormatShort()}. Zero characters were typed.",
                                isError: true, isDone: false, mutated: false);
                        }
                    }

                    IntPtr startFg = NativeMethods.GetRootWindow(NativeMethods.GetForegroundWindow());
                    string focusLogLabel = liveFocus is not null ? $"verified {liveFocus.FormatShort()}" : "console window";
                    Log($"Typing \"{Truncate(text, 45)}\" into {focusLogLabel} (commit={commit})");

                    var (typedChars, abortedMidType) = await _inputService.TypeTextChunkedAsync(
                        text,
                        ct,
                        verifyTargetStillActiveAsync: _ =>
                            Task.FromResult(startFg == IntPtr.Zero || NativeMethods.GetRootWindow(NativeMethods.GetForegroundWindow()) == startFg));

                    if (abortedMidType)
                    {
                        return TextOutcome(
                            $"Foreground window changed mid-typing after {typedChars}/{text.Length} characters; halted typing.",
                            isError: true, isDone: false, mutated: true);
                    }

                    if (commit is "enter" or "tab")
                    {
                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync(commit == "enter" ? "Enter" : "Tab", ct);
                    }

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(150, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Typed {typedChars} characters (commit={commit}). {telemetry}",
                        isError: false, isDone: false, mutated: true);
                }

                case "zoom":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    int cropW = GetOptionalInt(input, "width") ?? 640;
                    int cropH = GetOptionalInt(input, "height") ?? 400;

                    var crop = _screenCapture.CaptureNativeZoomCrop(scaleMap, mx, my, cropW, cropH, decisionFrame.NativeBgraPixels);
                    _activeZoom = new ActiveZoomRegion(turn, crop.ModelLeft, crop.ModelTop, crop.ModelRight, crop.ModelBottom, decisionFrame);

                    EmitState(AgentRunState.Annotating, dryRun);
                    _overlayWindow.ShowBoundingBox(
                        crop.PhysicalLeft,
                        crop.PhysicalTop,
                        crop.PhysicalWidth,
                        crop.PhysicalHeight,
                        $"1:1 Zoom [{crop.ModelLeft}..{crop.ModelRight}, {crop.ModelTop}..{crop.ModelBottom}]",
                        OverlayAccent.Annotation,
                        durationMs: 1100);

                    Log($"Captured 1:1 native zoom crop ({crop.PhysicalWidth}×{crop.PhysicalHeight}px) around ({mx}, {my}) -> model [{crop.ModelLeft}..{crop.ModelRight}, {crop.ModelTop}..{crop.ModelBottom}]");

                    string zoomGuide =
                        $"1:1 native physical-pixel zoom crop ({crop.PhysicalWidth}x{crop.PhysicalHeight} native pixels) centered on ({mx}, {my}). " +
                        $"Outer margin ruler numbers show exact full-screen model coordinates X in [{crop.ModelLeft}..{crop.ModelRight}] and Y in [{crop.ModelTop}..{crop.ModelBottom}]; " +
                        $"amber border triangles mark ({mx}, {my}). Pass your refined full-screen model (x, y) to click_point (or use click_element if the target is in UIA elements).";

                    return ImageAndTextOutcome(zoomGuide, crop.Base64Jpeg, isError: false);
                }

                case "click_point":
                case "click":
                case "double_click":
                case "right_click":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    string label = GetOptionalString(input, "label") ?? $"{name} ({mx},{my})";
                    string button = name switch
                    {
                        "double_click" => "double",
                        "right_click" => "right",
                        _ => (GetOptionalString(input, "button") ?? "left").Trim().ToLowerInvariant()
                    };
                    var modifiers = button == "left" ? GetOptionalStringList(input, "modifiers") : null;
                    string modPrefix = modifiers is { Count: > 0 } ? string.Join("+", modifiers) + "+" : string.Empty;
                    var (px, py) = scaleMap.ModelToPhysical(mx, my);

                    if (dryRun)
                    {
                        EmitState(AgentRunState.Clicking, dryRun: true);
                        _overlayWindow.ShowTargetHighlight(px, py, $"[DRY] {modPrefix}{label}", OverlayAccent.DryRun, durationMs: 1300);
                        await Task.Delay(previewMs, ct);
                        Log($"[DRY RUN] Would {modPrefix}{button}-click \"{label}\" at model ({mx}, {my}) -> physical ({px}, {py})");
                        await Task.Delay(220, ct);
                        return TextOutcome(BuildDryRunResult(modPrefix + button + "-click", mx, my), isError: false, isDone: false, mutated: false);
                    }

                    // Auto-evade Navigator's own capture-excluded MainWindow if the click targets pixels underneath it
                    if (_evadeSelfWindowAsync is not null)
                    {
                        await _evadeSelfWindowAsync(px, py);
                    }

                    // Guard 1: Per-point decision-time Z-order window stability & self-PID block (allows Taskbar/Tray/2nd-app clicks!)
                    if (!VerifyWindowAtPointUnchanged(zOrderAtDecision, px, py, out string hwndDriftReason))
                    {
                        Log($"click_point ({mx},{my}) aborted by window guard: {hwndDriftReason}");
                        return TextOutcome(
                            $"Click at ({mx}, {my}) aborted safely before SendInput: {hwndDriftReason} Re-observe the fresh screenshot.",
                            isError: true, isDone: false, mutated: true);
                    }

                    // Guard 2: Smart Zoom 1:1 native crop confirmation when display is downscaled and target is ungrounded/tiny
                    ActiveZoomRegion? matchedZoom = _activeZoom is { } az && az.ContainsModelPoint(mx, my, turn) ? az : null;
                    bool hasMagnificationGain = scaleMap.ScaleX > 1.05 || scaleMap.ScaleY > 1.05;
                    if (_settings.AutoZoomUngroundedClicks && hasMagnificationGain && matchedZoom is null)
                    {
                        var hitInfo = await _uiAutomation.HitTestPhysicalPointAsync(px, py, ct);
                        if (hitInfo.IsCrowdedOrTiny)
                        {
                            var crop = _screenCapture.CaptureNativeZoomCrop(scaleMap, mx, my, 640, 400, decisionFrame.NativeBgraPixels);
                            _activeZoom = new ActiveZoomRegion(turn, crop.ModelLeft, crop.ModelTop, crop.ModelRight, crop.ModelBottom, decisionFrame);

                            EmitState(AgentRunState.Annotating, dryRun: false);
                            _overlayWindow.ShowBoundingBox(
                                crop.PhysicalLeft,
                                crop.PhysicalTop,
                                crop.PhysicalWidth,
                                crop.PhysicalHeight,
                                $"Smart Zoom: {Truncate(label, 24)}",
                                OverlayAccent.Annotation,
                                durationMs: 1100);

                            string hitNote = hitInfo.HitInteractiveControl
                                ? $"small control {hitInfo.ControlType} \"{hitInfo.Name}\" ({hitInfo.PhysicalBounds.Width:F0}x{hitInfo.PhysicalBounds.Height:F0}px)"
                                : "unindexed/crowded region";

                            Log($"Smart Zoom triggered for click_point \"{label}\" at ({mx}, {my}) [{hitNote}] — requesting 1:1 confirmation.");

                            string promptText =
                                $"Smart Zoom precision check (no click sent yet): ({mx}, {my}) for \"{label}\" landed on {hitNote}. " +
                                $"Inspect the attached 1:1 native physical-pixel crop (outer margin numbers show exact full-screen model X in [{crop.ModelLeft}..{crop.ModelRight}] and Y in [{crop.ModelTop}..{crop.ModelBottom}]; amber border triangles mark your proposed ({mx}, {my})). " +
                                $"Call click_point again with confirmed or refined (x, y) inside this region (or use click_element / type_into_element if an indexed element fits) to execute.";

                            return ImageAndTextOutcome(promptText, crop.Base64Jpeg, isError: false);
                        }
                    }

                    // Show click-through preview (OverlayWindow has WDA_EXCLUDEFROMCAPTURE so GDI drift guard never sees it!)
                    EmitState(AgentRunState.Clicking, dryRun: false);
                    _overlayWindow.ShowTargetHighlight(
                        px,
                        py,
                        $"{modPrefix}{label}",
                        AccentForButton(button),
                        durationMs: previewMs + 550);

                    await Task.Delay(previewMs, ct);

                    // Guard 3: Re-check window at point + structure-normalized drift guard (against zoom frame if confirming a zoom, else turn frame!)
                    if (!VerifyWindowAtPointUnchanged(zOrderAtDecision, px, py, out string postPreviewHwndReason))
                    {
                        Log($"click_point ({mx},{my}) aborted after preview: {postPreviewHwndReason}");
                        return TextOutcome(
                            $"Click at ({mx}, {my}) aborted safely before SendInput: {postPreviewHwndReason}",
                            isError: true, isDone: false, mutated: true);
                    }

                    if (_settings.EnableDriftGuard)
                    {
                        ScreenCaptureFrame baselineForDrift = matchedZoom?.ZoomFrame ?? decisionFrame;
                        var drift = await _screenCapture.EvaluatePreClickDriftAsync(baselineForDrift, px, py, ct);
                        if (!drift.IsStable)
                        {
                            // Prevent animated-region livelock: if layout itself didn't drift from baseline (DriftFromDecision <= 0.018)
                            // and ONLY ongoing inter-frame animation (e.g. an adjacent spinner/video) already aborted this exact spot twice, allow click.
                            bool pureOngoingAnimation = drift.DriftFromDecision <= 0.018 && drift.OngoingMotion > 0;
                            bool sameSpotAsPriorMotionAbort = Math.Abs(px - _motionAbortTracker.Px) <= 28 && Math.Abs(py - _motionAbortTracker.Py) <= 28;
                            int nextMotionCount = pureOngoingAnimation
                                ? (sameSpotAsPriorMotionAbort ? _motionAbortTracker.Count + 1 : 1)
                                : 0;
                            _motionAbortTracker = (px, py, nextMotionCount);

                            if (!pureOngoingAnimation || nextMotionCount < 2)
                            {
                                Log($"Drift guard aborted click \"{label}\" at ({mx},{my}): {drift.Reason}");
                                await _screenCapture.WaitForUiSettleDetailedAsync(150, 1000, ct);
                                _activeZoom = null;
                                return TextOutcome(
                                    $"Click at ({mx}, {my}) aborted safely before SendInput: {drift.Reason} Re-aim using the fresh screenshot and updated UIA snapshot.",
                                    isError: true, isDone: false, mutated: true);
                            }

                            Log($"Proceeding with click \"{label}\" at ({mx},{my}) despite ongoing background animation (layout drift {drift.DriftFromDecision:P1} within tolerance).");
                        }
                    }

                    _motionAbortTracker = default;
                    _inputService.ReleaseCommonModifiers();
                    Log($"{modPrefix}{button}-click \"{label}\" at ({mx}, {my}) -> physical ({px}, {py})");
                    await DispatchMouseClickAsync(button, px, py, modifiers, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Executed {modPrefix}{button}-click \"{label}\" at ({mx}, {my}) [physical ({px}, {py})]. {telemetry}",
                        isError: false, isDone: false, mutated: true);
                }

                case "press_key":
                {
                    string key = GetOptionalString(input, "key") ?? string.Empty;
                    EmitState(AgentRunState.Typing, dryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would press key \"{key}\"");
                        await Task.Delay(220, ct);
                        return TextOutcome($"Dry Run (Overlay Only) active: skipped injecting key '{key}'.", isError: false, isDone: false, mutated: false);
                    }

                    Log($"Pressing key \"{key}\"");
                    await _inputService.PressKeyAsync(key, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(150, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Pressed key '{key}'. {telemetry}", isError: false, isDone: false, mutated: true);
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
                        return TextOutcome(BuildDryRunResult("scroll", mx, my), isError: false, isDone: false, mutated: false);
                    }

                    Log($"Scrolling {direction} ×{amount} at ({mx}, {my})");
                    await _inputService.ScrollAsync(px, py, direction, amount, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Scrolled {direction} by {amount} notches at ({mx}, {my}). {telemetry}", isError: false, isDone: false, mutated: true);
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
                        await Task.Delay(220, ct);
                        return TextOutcome($"Dry Run (Overlay Only) active: previewed drag from ({sx}, {sy}) to ({ex}, {ey}).", isError: false, isDone: false, mutated: false);
                    }

                    if (_settings.EnableDriftGuard)
                    {
                        var drift = await _screenCapture.EvaluatePreClickDriftAsync(decisionFrame, psx, psy, ct);
                        if (!drift.IsStable)
                        {
                            Log($"Drift guard aborted drag \"{label}\": {drift.Reason}");
                            return TextOutcome($"Drag aborted safely before SendInput: {drift.Reason}", isError: true, isDone: false, mutated: true);
                        }
                    }

                    Log($"Dragging \"{label}\" from ({sx}, {sy}) to ({ex}, {ey})");
                    await _inputService.DragAsync(psx, psy, pex, pey, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Dragged from ({sx}, {sy}) to ({ex}, {ey}). {telemetry}", isError: false, isDone: false, mutated: true);
                }

                case "run_powershell":
                {
                    string command = GetOptionalString(input, "command") ?? string.Empty;
                    string reason = GetOptionalString(input, "reason") ?? "PowerShell operation";
                    int timeoutSec = Math.Clamp(GetOptionalInt(input, "timeout_seconds") ?? 15, 5, 45);

                    if (string.IsNullOrWhiteSpace(command))
                    {
                        return TextOutcome("PowerShell command was empty.", isError: true, isDone: false, mutated: false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would run PowerShell ({reason}): {Truncate(command.Replace('\n', ' '), 120)}");
                        await Task.Delay(200, ct);
                        return TextOutcome($"Dry Run (Overlay Only) active: skipped running PowerShell command ({reason}).", isError: false, isDone: false, mutated: false);
                    }

                    Log($"PowerShell ({reason}): {Truncate(command.Replace('\r', ' ').Replace('\n', ' '), 120)}");
                    var (exitCode, outputText, timedOut) = await ExecutePowerShellAsync(command, timeoutSec, ct);

                    string statusNote = timedOut ? $"Timed out after {timeoutSec}s." : $"ExitCode={exitCode}.";
                    Log($"PowerShell finished ({statusNote} {outputText.Length} chars output).");

                    bool isErr = timedOut || exitCode != 0;
                    string resultBody = string.IsNullOrWhiteSpace(outputText)
                        ? $"{statusNote} (no output)"
                        : $"{statusNote}\n{outputText}";

                    return TextOutcome(resultBody, isError: isErr, isDone: false, mutated: true);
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
                    return TextOutcome($"Drew overlay annotation '{label}' at ({mx}, {my}) for {durationMs}ms.", isError: false, isDone: false, mutated: false);
                }

                case "wait":
                {
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1000, 200, 5000);
                    string reason = GetOptionalString(input, "reason") ?? "UI update";
                    EmitState(AgentRunState.Waiting, dryRun);
                    Log($"Waiting {durationMs}ms ({reason})");
                    await Task.Delay(durationMs, ct);
                    return TextOutcome($"Waited {durationMs}ms.", isError: false, isDone: false, mutated: true);
                }

                case "done":
                {
                    string summary = GetOptionalString(input, "summary") ?? "Task complete.";
                    Log($"Done: {summary}");
                    return TextOutcome(summary, isError: false, isDone: true, mutated: false);
                }

                default:
                    Log($"Unknown tool call '{name}'.");
                    return TextOutcome($"Unsupported tool '{name}'.", isError: true, isDone: false, mutated: false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Tool '{call.Name}' failed: {ex.Message}");
            return TextOutcome($"Tool execution error: {ex.Message}", isError: true, isDone: false, mutated: true);
        }
    }

    private async Task DispatchMouseClickAsync(
        string button,
        int physicalX,
        int physicalY,
        IReadOnlyList<string>? modifiers,
        CancellationToken ct)
    {
        if (button == "double")
        {
            await _inputService.DoubleClickAsync(physicalX, physicalY, ct);
        }
        else if (button == "right")
        {
            await _inputService.RightClickAsync(physicalX, physicalY, ct);
        }
        else
        {
            await _inputService.LeftClickAsync(physicalX, physicalY, ct, modifiers);
        }
    }

    private async Task<string> FormatPostActionTelemetryAsync(UiSettleResult settle, CancellationToken ct)
    {
        var focus = await _uiAutomation.QueryLiveFocusSummaryAsync(ct);
        string focusText = focus is not null ? focus.FormatShort() : "none";
        string settleState = settle.Settled
            ? $"settled=true ({settle.ElapsedMs}ms, diff={settle.ResidualDiff:P2})"
            : $"settled=false/ongoing-motion ({settle.ElapsedMs}ms, diff={settle.ResidualDiff:P2})";
        return $"Focused now: {focusText}. Screen {settleState}.";
    }

    private static List<WindowZOrderEntry> CaptureTopLevelWindowZOrder()
    {
        var list = new List<WindowZOrderEntry>(32);
        uint selfPid = (uint)Environment.ProcessId;
        IntPtr cursor = NativeMethods.GetTopWindow(IntPtr.Zero);
        int guard = 0;

        while (cursor != IntPtr.Zero && guard++ < 180)
        {
            if (NativeMethods.IsWindowVisible(cursor) && !NativeMethods.IsIconic(cursor))
            {
                NativeMethods.GetWindowThreadProcessId(cursor, out uint pid);
                if (pid != 0 && pid != selfPid)
                {
                    long exStyle = NativeMethods.GetWindowLongPtrSafe(cursor, NativeMethods.GWL_EXSTYLE).ToInt64();
                    if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) == 0)
                    {
                        bool cloaked = NativeMethods.DwmGetWindowAttribute(cursor, NativeMethods.DWMWA_CLOAKED, out int cVal, sizeof(int)) == 0 && cVal != 0;
                        if (!cloaked && NativeMethods.GetWindowRect(cursor, out var rect) && rect.Width >= 16 && rect.Height >= 16)
                        {
                            list.Add(new WindowZOrderEntry(cursor, pid, rect));
                        }
                    }
                }
            }

            cursor = NativeMethods.GetWindow(cursor, NativeMethods.GW_HWNDNEXT);
        }

        return list;
    }

    private static bool HitsSelfProcessWindow(int physicalX, int physicalY)
    {
        IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = physicalX, Y = physicalY });
        if (hit == IntPtr.Zero)
        {
            return false;
        }

        IntPtr root = NativeMethods.GetRootWindow(hit);
        NativeMethods.GetWindowThreadProcessId(root, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static bool VerifyWindowAtPointUnchanged(
        IReadOnlyList<WindowZOrderEntry> decisionZOrder,
        int targetPx,
        int targetPy,
        out string reason)
    {
        reason = string.Empty;
        IntPtr hitHwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = targetPx, Y = targetPy });
        if (hitHwnd == IntPtr.Zero)
        {
            return true;
        }

        IntPtr hitRoot = NativeMethods.GetRootWindow(hitHwnd);
        NativeMethods.GetWindowThreadProcessId(hitRoot, out uint hitPid);

        // Never allow clicking Navigator's own topmost capture-excluded control window!
        if (hitPid == (uint)Environment.ProcessId)
        {
            reason = $"Target point ({targetPx}, {targetPy}) is covered by Navigator's own floating control window.";
            return false;
        }

        WindowZOrderEntry? expected = null;
        foreach (var entry in decisionZOrder)
        {
            if (targetPx >= entry.Rect.Left && targetPx < entry.Rect.Right
                && targetPy >= entry.Rect.Top && targetPy < entry.Rect.Bottom)
            {
                expected = entry;
                break;
            }
        }

        if (expected is null)
        {
            return true;
        }

        var exp = expected.Value;
        if (hitRoot != exp.RootHwnd && hitPid != exp.ProcessId)
        {
            string hitClass = NativeMethods.GetWindowClassName(hitRoot);
            reason = $"Window at ({targetPx}, {targetPy}) changed since screenshot (now '{hitClass}', 0x{hitRoot:X}).";
            return false;
        }

        if (NativeMethods.GetWindowRect(exp.RootHwnd, out var nowRect))
        {
            if (Math.Abs(nowRect.Left - exp.Rect.Left) > 12
                || Math.Abs(nowRect.Top - exp.Rect.Top) > 12
                || Math.Abs(nowRect.Width - exp.Rect.Width) > 14
                || Math.Abs(nowRect.Height - exp.Rect.Height) > 14)
            {
                reason = "Target window moved or resized since the screenshot was captured.";
                return false;
            }
        }

        return true;
    }

    private static bool DidUserMoveMouseDuringInference(
        uint preInferenceInputTick,
        NativeMethods.POINT preInferenceCursor)
    {
        uint nowTick = NativeMethods.GetLastInputTick();
        if (nowTick == preInferenceInputTick)
        {
            return false;
        }

        if (!NativeMethods.GetCursorPos(out var nowCursor))
        {
            return false;
        }

        int dx = Math.Abs(nowCursor.X - preInferenceCursor.X);
        int dy = Math.Abs(nowCursor.Y - preInferenceCursor.Y);
        return (dx + dy) > 42;
    }

    private bool IsBlockedByUipi(IntPtr targetRootHwnd, out string message)
    {
        message = string.Empty;
        if (_selfElevated || targetRootHwnd == IntPtr.Zero)
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(targetRootHwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return false;
        }

        if (NativeMethods.IsProcessElevated(pid) == true)
        {
            message = "Target window is running as Administrator, so Windows UIPI blocks non-elevated mouse/keyboard SendInput. Restart Navigator as Administrator to control elevated windows.";
            return true;
        }

        return false;
    }

    private static bool IsPhysicalInputTool(string toolName) =>
        toolName is "click_element" or "type_into_element" or "type_text"
                 or "click_point" or "click" or "double_click" or "right_click"
                 or "press_key" or "scroll" or "drag";

    private static OverlayAccent AccentForButton(string button) => button switch
    {
        "double" => OverlayAccent.DoubleClick,
        "right" => OverlayAccent.RightClick,
        _ => OverlayAccent.Click
    };

    private static string ResolveCommitKey(JsonObject input)
    {
        string? commit = GetOptionalString(input, "commit")?.Trim().ToLowerInvariant();
        if (commit is "enter" or "tab" or "none")
        {
            return commit;
        }

        // Backward-compatible fallback if press_enter boolean is passed
        if (GetOptionalBool(input, "press_enter") == true)
        {
            return "enter";
        }

        return "none";
    }

    private static ToolExecutionOutcome TextOutcome(string text, bool isError, bool isDone, bool mutated) =>
        new(JsonValue.Create(text)!, isError, isDone, mutated);

    private static ToolExecutionOutcome ImageAndTextOutcome(string text, string base64Jpeg, bool isError)
    {
        var contentArr = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            },
            new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject
                {
                    ["type"] = "base64",
                    ["media_type"] = "image/jpeg",
                    ["data"] = base64Jpeg
                }
            }
        };

        // Zoom does not mutate the OS screen and keeps the current turn's zoom region active for the next turn.
        return new ToolExecutionOutcome(contentArr, isError, IsDone: false, MutatedOrInvalidatedScreen: true);
    }

    private static string BuildTurnHeaderText(
        string instruction,
        int turn,
        int maxTurns,
        bool dryRun,
        ScreenCaptureFrame frame)
    {
        string modeNote = dryRun
            ? "MODE: Dry Run (Overlay Only) is ENABLED. Your tool calls will draw visual highlights on the user's screen without injecting OS clicks/keys. Preview the target action(s) clearly and call done once you have shown where to act.\n"
            : string.Empty;

        string diffNote = turn == 1
            ? "Initial frame."
            : $"Full-screen pixel delta since previous turn: {frame.DiffFromPrevious:P2}.";

        return $"""
            User instruction: {instruction}
            Turn: {turn}/{maxTurns}
            {modeNote}Screenshot coordinate space: {frame.ScaleMap.TargetWidth}x{frame.ScaleMap.TargetHeight} (physical monitor {frame.ScaleMap.PhysicalWidth}x{frame.ScaleMap.PhysicalHeight}).
            {diffNote}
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
                // Ignore kill errors if process exited concurrently.
            }
        }

        var combined = new StringBuilder();
        if (stdout.Length > 0)
        {
            combined.Append(stdout.ToString().TrimEnd());
        }

        if (stderr.Length > 0)
        {
            if (combined.Length > 0)
            {
                combined.AppendLine();
            }

            combined.Append("STDERR: ").Append(stderr.ToString().TrimEnd());
        }

        string text = combined.ToString();
        if (text.Length > maxOutputChars)
        {
            text = text[..maxOutputChars] + "\n...(truncated)";
        }

        int exitCode = timedOut ? -1 : process.ExitCode;
        return (exitCode, text, timedOut);
    }

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLen
            ? value
            : value[..(maxLen - 3)] + "...";
}
