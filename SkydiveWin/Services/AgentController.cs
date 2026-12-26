using System.Diagnostics;
using System.Text.Json.Nodes;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Orchestrates the precision-hardened desktop agent loop:
/// aspect-safe capture + seeded UIA snapshot -> single-action Claude turn (append-only history +
/// server-side context editing + moving prompt cache) -> user-input/UIPI/HWND/occlusion/drift/send guards ->
/// verified-focus typing, Smart Zoom 1:1 confirmation, smooth cursor glide, and safe PowerShell tools.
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
        bool MutatedOrInvalidatedScreen,
        bool RequestFreshScreenshot = false,
        IntPtr FocusedWindowHandle = default);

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
        Func<string?>? apiKeyProvider = null,
        Func<int, int, Task<bool>>? evadeSelfWindowAsync = null)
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
        _evadeSelfWindowAsync = evadeSelfWindowAsync;
        _selfElevated = NativeMethods.IsProcessElevated((uint)Environment.ProcessId) == true;
    }

    public bool IsRunning => Interlocked.CompareExchange(ref _runningFlag, 0, 0) == 1;
    public bool CanContinue => !IsRunning && _resumableHistory is { Count: > 0 } && !string.IsNullOrWhiteSpace(_resumableInstruction);

    public TokenUsageSnapshot SessionUsage => _sessionUsage;

    public event Action<string>? LogMessage;
    public event Action<string>? ActivityMessage;
    public event Action<AgentRunState, TokenUsageSnapshot, bool>? StateChanged;

    public Task RunAsync(
        string instruction,
        bool dryRun,
        IntPtr preferredTargetWindow,
        CancellationToken cancellationToken,
        SelectedScreenRegion? selectedRegion = null)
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
            lastImageTurn: 0,
            initialScaleMap: null,
            selectedRegion: selectedRegion,
            cancellationToken: cancellationToken);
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
            selectedRegion: null,
            cancellationToken: cancellationToken);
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
        SelectedScreenRegion? selectedRegion,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _runningFlag, 1) == 1)
        {
            throw new InvalidOperationException("An agent run is already in progress.");
        }

        try
        {
            // Tier-0 local exact-match fast-path (0 tokens, <50ms) for fresh runs
            if (startTurnOffset == 0 && selectedRegion is null)
            {
                var fastMatch = LocalFastPathService.TryMatch(instruction);
                if (fastMatch is not null)
                {
                    EmitState(AgentRunState.Typing, dryRun);
                    string summary = await _fastPath.ExecuteAsync(fastMatch, _inputService, dryRun, cancellationToken);
                    _sessionUsage = _sessionUsage.AddFastPath();
                    Log(summary);
                    EmitActivity(dryRun ? $"Preview: {fastMatch.Description}" : fastMatch.Description);
                    _overlay.ShowToast(
                        dryRun ? "Preview Only" : "Done",
                        fastMatch.Description,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                        durationMs: 2800);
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
                EmitActivity(selectedRegion is not null
                    ? (dryRun ? "Previewing request for selected area..." : "Looking at your selected area...")
                    : (dryRun ? "Previewing request..." : "Working on your request..."));
            }
            else
            {
                EmitActivity("Continuing...");
            }

            double runStartCost = _sessionUsage.EstimatedCostUsd;
            int totalTurnBudget = startTurnOffset + _settings.MaxTurns;
            int consecutiveTruncations = 0;
            IntPtr activeTargetWindow = selectedRegion is { AnchorWindowHandle: var ah } && ah != IntPtr.Zero
                ? ah
                : preferredTargetWindow;
            ScreenScaleMap activeScaleMap = initialScaleMap ?? _screenCapture.GetCurrentScaleMap();
            bool forceNextScreenshot = false;
            SelectedScreenRegion? pendingSelectedRegion = selectedRegion;
            IntPtr regionAnchorHwnd = selectedRegion?.AnchorWindowHandle ?? IntPtr.Zero;

            for (int turn = startTurnOffset + 1; turn <= totalTurnBudget; turn++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                double runCostSoFar = _sessionUsage.EstimatedCostUsd - runStartCost;
                if (runCostSoFar >= _settings.MaxCostUsd)
                {
                    Log($"Stopped: session run cost (${runCostSoFar:F4}) reached MaxCostUsd (${_settings.MaxCostUsd:F2}).");
                    EmitActivity("Paused — reached safety budget for this request.");
                    EmitState(AgentRunState.Stopped, dryRun);
                    return;
                }

                EmitState(AgentRunState.Thinking, dryRun);

                // 1. Capture native + scaled frame once (encoding JPEG and committing diff baseline only when sent)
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

                var zOrderAtDecision = CaptureTopLevelWindowZOrder();
                var uiContext = await _uiAutomation.ExtractForegroundContextAsync(
                    frame.ScaleMap,
                    activeTargetWindow,
                    cancellationToken);

                IntPtr decisionRootHwnd = NativeMethods.GetRootWindow(uiContext.TargetWindowHandle);

                string windowDesc = string.IsNullOrWhiteSpace(uiContext.WindowTitle)
                    ? (string.IsNullOrWhiteSpace(uiContext.ProcessName) ? "Desktop" : uiContext.ProcessName)
                    : uiContext.WindowTitle;

                string focusShort = uiContext.Focused is not null
                    ? $" · Focus: {Truncate(uiContext.Focused.FormatShort(), 36)}"
                    : string.Empty;

                string imgNote = includeImage
                    ? $"{frame.ScaleMap.TargetWidth}×{frame.ScaleMap.TargetHeight}"
                    : "image skipped";

                Log($"Turn {turn}/{totalTurnBudget} · {frame.ScaleMap.PhysicalWidth}×{frame.ScaleMap.PhysicalHeight} -> " +
                    $"{imgNote} (diff {frame.DiffFromPrevious:P2}) · " +
                    $"Snap #{uiContext.SnapshotId}: {uiContext.Elements.Count} controls in \"{Truncate(windowDesc, 32)}\"{focusShort}");

                // 2. Append user turn (strictly append-only):
                //    - When replying to tool_use, attach the fresh screenshot + UIA snapshot inside the LAST tool_result.
                //    - On Turn 1 (or max_tokens retry with no pending tool results), send a plain user message.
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
                    bool deferImageToSiblingBlocks = false;
                    for (int i = 0; i < pendingToolResults.Count; i++)
                    {
                        var tr = pendingToolResults[i];
                        if (i == pendingToolResults.Count - 1)
                        {
                            // Anthropic Messages API forbids non-text blocks (e.g. image) inside a tool_result with is_error=true.
                            bool isErrorResult = tr["is_error"]?.GetValue<bool>() == true;
                            if (isErrorResult && includeImage)
                            {
                                deferImageToSiblingBlocks = true;
                            }
                            else
                            {
                                AttachObservationToToolResult(tr, statePrompt, includeImage ? frame.Base64Jpeg : null);
                            }
                        }

                        userContent.Add(tr);
                    }

                    if (deferImageToSiblingBlocks)
                    {
                        userContent.Add(BuildImageBlock(frame.Base64Jpeg));
                        userContent.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = statePrompt
                        });
                    }

                    pendingToolResults.Clear();
                }
                else
                {
                    if (includeImage)
                    {
                        userContent.Add(BuildImageBlock(frame.Base64Jpeg));
                    }

                    if (pendingSelectedRegion is not null)
                    {
                        ScreenCaptureFrame? cropFrame = pendingSelectedRegion.CropFrame;
                        if (cropFrame is null)
                        {
                            var (cropW, cropH) = ScreenCaptureService.ComputeOptimalModelDimensions(
                                pendingSelectedRegion.PhysicalWidth,
                                pendingSelectedRegion.PhysicalHeight);
                            var cropScaleMap = new ScreenScaleMap(
                                pendingSelectedRegion.PhysicalLeft,
                                pendingSelectedRegion.PhysicalTop,
                                pendingSelectedRegion.PhysicalWidth,
                                pendingSelectedRegion.PhysicalHeight,
                                cropW,
                                cropH);
                            cropFrame = await Task.Run(
                                () => _screenCapture.CaptureRegion(cropScaleMap, updateBaseline: false, encodeJpeg: true),
                                cancellationToken);
                        }

                        if (!string.IsNullOrEmpty(cropFrame.Base64Jpeg))
                        {
                            var (rx, ry, rw, rh) = frame.ScaleMap.PhysicalRectToModel(
                                pendingSelectedRegion.PhysicalLeft,
                                pendingSelectedRegion.PhysicalTop,
                                pendingSelectedRegion.PhysicalWidth,
                                pendingSelectedRegion.PhysicalHeight);

                            userContent.Add(BuildImageBlock(cropFrame.Base64Jpeg));
                            statePrompt += $"\n\nUser-selected focus area (crisp native crop attached above): full-screen coordinates x={rx}, y={ry}, width={rw}, height={rh} (right={rx + rw}, bottom={ry + rh}). Focus your answer and any pinned highlights on this selected area.";
                        }

                        pendingSelectedRegion = null;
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

                // Record user hardware input baseline immediately before inference (zero SendInput occurs during API call)
                uint preInferenceInputTick = NativeMethods.GetLastInputTick();
                NativeMethods.GetCursorPos(out var preInferenceCursor);

                // 3. Call Anthropic Messages API (append-only + server-side context editing + configured effort)
                var turnSw = Stopwatch.StartNew();
                var response = await _claudeClient.SendTurnAsync(
                    apiKey,
                    _settings.Model,
                    history,
                    activeScaleMap.TargetWidth,
                    activeScaleMap.TargetHeight,
                    _settings.Effort,
                    cancellationToken);
                turnSw.Stop();

                // 4. Update token, speed & dollar cost telemetry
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
                    turnCost,
                    Math.Max(1, turnSw.ElapsedMilliseconds));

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
                            : "Unable to complete that request.";
                        Log($"Refused by model (stop_reason=refusal): {Truncate(reason, 220)}");
                        EmitActivity(Truncate(reason, 220));
                        _overlay.ShowToast("Unable to proceed", Truncate(reason, 200), OverlayAccent.DryRun, durationMs: 5000);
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
                        EmitActivity("Stopped — could not finish the response. Please try a simpler request.");
                        EmitState(AgentRunState.Stopped, dryRun);
                        return;
                    }

                    string finalNote = response.TextBlocks.Count > 0
                        ? string.Join(" ", response.TextBlocks)
                        : "Done.";
                    Log("Completed (no further tool actions requested).");
                    EmitActivity(Truncate(finalNote, 240));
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

                    if (skipRemainingInTurn && (taskDone || toolCall.Name != "screenshot"))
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
                        regionAnchorHwnd,
                        zOrderAtDecision,
                        preInferenceInputTick,
                        preInferenceCursor,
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
            _resumablePreferredTargetWindow = activeTargetWindow;
            _resumableScaleMap = activeScaleMap;
            _resumableLastImageTurn = lastImageTurn;
            _completedTurnsSoFar = totalTurnBudget;

            Log($"Reached turn limit ({totalTurnBudget}). Click Continue to resume for {_settings.MaxTurns} more turns.");
            EmitActivity("Paused — click Continue to keep going.");
            EmitState(AgentRunState.Idle, dryRun);
        }
        finally
        {
            _overlay.HideActionHud();
            _overlay.ClearSelectedRegionFrame();
            Interlocked.Exchange(ref _runningFlag, 0);
        }
    }

    private async Task<ToolExecutionOutcome> ExecuteToolCallAsync(
        ClaudeToolCall call,
        int turn,
        ScreenCaptureFrame decisionFrame,
        ForegroundUiContext uiContext,
        IntPtr decisionRootHwnd,
        IntPtr regionAnchorHwnd,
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
            int glideMs = _settings.SmoothCursorGlide ? _settings.CursorGlideMs : 0;

            // Check if the human user physically moved the mouse significantly while Claude was thinking
            if (!dryRun && IsPhysicalInputTool(name) && DidUserMoveMouseDuringInference(preInferenceInputTick, preInferenceCursor))
            {
                Log("Paused action: detected user mouse movement during planning. Re-observing screen.");
                return TextOutcome(
                    "Action skipped safely because the user moved the mouse while planning. Observe the updated screen before continuing.",
                    isError: true,
                    isDone: false,
                    mutated: true,
                    requestFreshScreenshot: true);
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
                        return TextOutcome(resolved.ErrorOrOcclusionReason, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    OverlayAccent accent = dryRun ? OverlayAccent.DryRun : AccentForButton(button);
                    string badge = $"#{elementId} {resolved.ElementLabel}";

                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlay.ShowActionHud($"{modPrefix}{button}-click: {Truncate(resolved.ElementLabel, 34)}", accent);
                    _overlay.ShowTargetHighlight(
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

                    // Re-verify live position after preview so mid-animation shifts are caught before SendInput
                    var postPreview = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!postPreview.Success || postPreview.IsOccluded)
                    {
                        Log($"click_element #{elementId} aborted after preview: {postPreview.ErrorOrOcclusionReason}");
                        return TextOutcome(postPreview.ErrorOrOcclusionReason, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    if (Math.Abs(postPreview.PhysicalClickX - resolved.PhysicalClickX) > 22
                        || Math.Abs(postPreview.PhysicalClickY - resolved.PhysicalClickY) > 22)
                    {
                        Log($"click_element #{elementId} aborted: element was still moving during preview.");
                        await _screenCapture.WaitForUiSettleDetailedAsync(150, 900, ct);
                        return TextOutcome(
                            $"Element #{elementId} (\"{resolved.ElementLabel}\") moved while preparing to click. Click aborted safely; re-aim on the settled frame.",
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    // Gate clicking Send / Post / Reply buttons inside mail and chat apps.
                    if (button == "left" && SendGuardPolicy.IsSendLabel(postPreview.ElementLabel))
                    {
                        var (clickAllowed, sendNote) = await CheckSendGuardAsync(
                            $"click \"{postPreview.ElementLabel}\"",
                            $"Click element #{elementId} '{postPreview.ElementLabel}' ({postPreview.ControlType})",
                            uiContext,
                            ct);
                        if (!clickAllowed)
                        {
                            return TextOutcome(sendNote, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
                    }

                    if (_evadeSelfWindowAsync is not null)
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
                    EmitActivity($"Clicking \"{Truncate(resolved.ElementLabel, 40)}\"");
                    if (glideMs > 0)
                    {
                        var (curX, curY) = InputService.GetCurrentCursorPhysicalPosition();
                        _overlay.ShowCursorTrail(curX, curY, postPreview.PhysicalClickX, postPreview.PhysicalClickY);
                    }

                    await DispatchMouseClickAsync(button, postPreview.PhysicalClickX, postPreview.PhysicalClickY, modifiers, glideMs, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Clicked element #{elementId} (\"{resolved.ElementLabel}\") at live physical ({postPreview.PhysicalClickX}, {postPreview.PhysicalClickY}). {telemetry}",
                        isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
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
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    string badge = $"Type -> #{elementId} {Truncate(resolved.ElementLabel, 22)}";
                    EmitState(AgentRunState.Typing, dryRun);
                    _overlay.ShowActionHud($"Typing into {Truncate(resolved.ElementLabel, 30)}", dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey);
                    _overlay.ShowTargetHighlight(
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

                    // Gate embedded newlines in messaging contexts before focusing/typing because TypeTextAsync maps \n/\r to Return.
                    if (SendGuardPolicy.TextContainsLineBreak(text))
                    {
                        var (newlineAllowed, sendNote) = await CheckSendGuardAsync(
                            "Enter (newline in text)",
                            $"Type text with newline into #{elementId} '{resolved.ElementLabel}': \"{Truncate(text.Replace('\r', ' ').Replace('\n', ' '), 120)}\"",
                            uiContext,
                            ct);
                        if (!newlineAllowed)
                        {
                            return TextOutcome(sendNote, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
                    }

                    var postPreview = await _uiAutomation.ResolveLiveElementForActionAsync(snapshotId, elementId, scaleMap, ct);
                    if (!postPreview.Success || postPreview.IsOccluded)
                    {
                        Log($"type_into_element #{elementId} aborted after preview: {postPreview.ErrorOrOcclusionReason}");
                        return TextOutcome($"{postPreview.ErrorOrOcclusionReason} Zero characters were typed.", isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    if (Math.Abs(postPreview.PhysicalClickX - resolved.PhysicalClickX) > 22
                        || Math.Abs(postPreview.PhysicalClickY - resolved.PhysicalClickY) > 22)
                    {
                        Log($"type_into_element #{elementId} aborted: target moved during preview.");
                        return TextOutcome(
                            $"Target #{elementId} (\"{resolved.ElementLabel}\") moved while preparing to focus. Zero characters were typed; re-observe settled frame.",
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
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
                    if (glideMs > 0)
                    {
                        var (curX, curY) = InputService.GetCurrentCursorPhysicalPosition();
                        _overlay.ShowCursorTrail(curX, curY, postPreview.PhysicalClickX, postPreview.PhysicalClickY);
                    }
                    await _inputService.LeftClickAsync(postPreview.PhysicalClickX, postPreview.PhysicalClickY, ct, glideMs: glideMs);

                    // 2. Poll UIA focus up to 520ms — send ZERO keystrokes if focus remained in another field!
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
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    // 3. Optional clear after focus is verified
                    if (mode == "replace")
                    {
                        await _inputService.ClearFocusedFieldAsync(ct);
                    }

                    // 4. Type in chunks while verifying foreground window stays stable
                    IntPtr expectedRoot = NativeMethods.GetRootWindow(postPreview.TargetWindowHwnd);
                    bool sensitiveField = UserFacingFormatter.IsSensitiveInputLabel(resolved.ElementLabel);
                    Log(sensitiveField
                        ? $"Typing [masked] into verified #{elementId} \"{resolved.ElementLabel}\" (mode={mode}, commit={commit})"
                        : $"Typing \"{Truncate(text, 42)}\" into verified #{elementId} \"{resolved.ElementLabel}\" (mode={mode}, commit={commit})");
                    EmitActivity(sensitiveField
                        ? "Entering protected text..."
                        : $"Typing into \"{Truncate(resolved.ElementLabel, 36)}\"");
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
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    await Task.Delay(50, ct);
                    string? readback = await _uiAutomation.TryReadElementValueAsync(snapshotId, elementId, ct);

                    if (commit == "enter")
                    {
                        var (enterAllowed, sendNote) = await CheckSendGuardAsync(
                            "Enter",
                            $"Type \"{Truncate(text, 120)}\" into #{elementId} '{resolved.ElementLabel}' + Enter",
                            uiContext,
                            ct);
                        if (!enterAllowed)
                        {
                            return TextOutcome($"Typed {typedChars} characters into #{elementId}, but {sendNote}", isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }

                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync("Enter", ct);
                    }
                    else if (commit == "tab")
                    {
                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync("Tab", ct);
                    }

                    _activeZoom = null;
                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    string readbackNote = !string.IsNullOrWhiteSpace(readback)
                        ? $" Value readback before commit: \"{Truncate(readback, 60)}\"."
                        : string.Empty;

                    return TextOutcome(
                        $"Focused and typed {typedChars} characters into #{elementId} (\"{resolved.ElementLabel}\", commit={commit}).{readbackNote} {telemetry}",
                        isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
                }

                case "type_text":
                {
                    // Coordinate-free verified typing into the currently focused editable element
                    string text = GetOptionalString(input, "text") ?? string.Empty;
                    string? expectedFocus = GetOptionalString(input, "expected_focus");
                    string commit = ResolveCommitKey(input);

                    EmitState(AgentRunState.Typing, dryRun);
                    bool likelySensitive = UserFacingFormatter.IsSensitiveInputLabel(expectedFocus);
                    _overlay.ShowActionHud(
                        likelySensitive
                            ? "Entering protected text..."
                            : !string.IsNullOrWhiteSpace(expectedFocus)
                                ? $"Typing into {Truncate(expectedFocus, 32)}"
                                : "Typing...",
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would type \"{Truncate(text, 40)}\" into current focus (expected={expectedFocus ?? "any"}, commit={commit})");
                        await Task.Delay(220, ct);
                        return TextOutcome(
                            $"Dry Run (Overlay Only) active: previewed type_text (\"{Truncate(text, 40)}\") without injecting keystrokes.",
                            isError: false, isDone: false, mutated: false);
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
                            return TextOutcome(sendNote, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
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
                    bool focusIsSensitive = likelySensitive
                        || UserFacingFormatter.IsSensitiveInputLabel(liveFocus?.Name)
                        || UserFacingFormatter.IsSensitiveInputLabel(liveFocus?.Role);
                    string focusLogLabel = liveFocus is not null ? $"verified {liveFocus.FormatShort()}" : "console window";
                    Log(focusIsSensitive
                        ? $"Typing [masked] into {focusLogLabel} (commit={commit})"
                        : $"Typing \"{Truncate(text, 45)}\" into {focusLogLabel} (commit={commit})");
                    EmitActivity(focusIsSensitive
                        ? "Entering protected text..."
                        : !string.IsNullOrWhiteSpace(liveFocus?.Name)
                            ? $"Typing into \"{Truncate(liveFocus.Name, 36)}\""
                            : "Typing...");

                    var (typedChars, abortedMidType) = await _inputService.TypeTextChunkedAsync(
                        text,
                        ct,
                        verifyTargetStillActiveAsync: _ =>
                            Task.FromResult(startFg == IntPtr.Zero || NativeMethods.GetRootWindow(NativeMethods.GetForegroundWindow()) == startFg));

                    if (abortedMidType)
                    {
                        return TextOutcome(
                            $"Foreground window changed mid-typing after {typedChars}/{text.Length} characters; halted typing.",
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    if (commit == "enter")
                    {
                        var (enterAllowed, sendNote) = await CheckSendGuardAsync("Enter", $"Type \"{Truncate(text, 120)}\" + Enter", uiContext, ct);
                        if (!enterAllowed)
                        {
                            return TextOutcome($"Typed {typedChars} characters into field, but {sendNote}", isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }

                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync("Enter", ct);
                    }
                    else if (commit == "tab")
                    {
                        await Task.Delay(45, ct);
                        await _inputService.PressKeyAsync("Tab", ct);
                    }

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(150, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Typed {typedChars} characters (commit={commit}). {telemetry}",
                        isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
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
                    _overlay.ShowActionHud("Inspecting closely...", OverlayAccent.Annotation);
                    _overlay.ShowBoundingBox(
                        crop.PhysicalLeft,
                        crop.PhysicalTop,
                        crop.PhysicalWidth,
                        crop.PhysicalHeight,
                        "Inspecting area",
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
                        _overlay.ShowActionHud($"Preview: {label}", OverlayAccent.DryRun);
                        _overlay.ShowTargetHighlight(px, py, $"Preview: {label}", OverlayAccent.DryRun, durationMs: 1300);
                        await Task.Delay(previewMs, ct);
                        Log($"[DRY RUN] Would {modPrefix}{button}-click \"{label}\" at model ({mx}, {my}) -> physical ({px}, {py})");
                        await Task.Delay(220, ct);
                        return TextOutcome(BuildDryRunResult(modPrefix + button + "-click", mx, my), isError: false, isDone: false, mutated: false);
                    }

                    // Gate clicking Send / Post / Reply buttons inside mail and chat apps before Smart Zoom / SendInput.
                    if (button == "left" && SendGuardPolicy.IsSendButtonClick(uiContext, mx, my, out string sendBtnName))
                    {
                        var (clickAllowed, sendNote) = await CheckSendGuardAsync(
                            $"click \"{sendBtnName}\"",
                            $"Click button '{sendBtnName}' at ({mx}, {my})",
                            uiContext,
                            ct);
                        if (!clickAllowed)
                        {
                            return TextOutcome(sendNote, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
                    }

                    // Auto-evade Navigator's own capture-excluded MainWindow if the click targets pixels underneath it
                    if (_evadeSelfWindowAsync is not null)
                    {
                        await _evadeSelfWindowAsync(px, py);
                    }

                    // Guard 1: Per-point decision-time Z-order window stability & self-PID block
                    if (!VerifyWindowAtPointUnchanged(zOrderAtDecision, px, py, out string hwndDriftReason))
                    {
                        Log($"click_point ({mx},{my}) aborted by window guard: {hwndDriftReason}");
                        return TextOutcome(
                            $"Click at ({mx}, {my}) aborted safely before SendInput: {hwndDriftReason} Re-observe the fresh screenshot.",
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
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
                            _overlay.ShowActionHud($"Checking target: {Truncate(label, 30)}", OverlayAccent.Annotation);
                            _overlay.ShowBoundingBox(
                                crop.PhysicalLeft,
                                crop.PhysicalTop,
                                crop.PhysicalWidth,
                                crop.PhysicalHeight,
                                $"Checking: {Truncate(label, 24)}",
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
                    OverlayAccent clickAccent = AccentForButton(button);
                    EmitState(AgentRunState.Clicking, dryRun: false);
                    _overlay.ShowActionHud($"{modPrefix}{button}-click: {label}", clickAccent);
                    _overlay.ShowTargetHighlight(
                        px,
                        py,
                        $"{modPrefix}{label}",
                        clickAccent,
                        durationMs: previewMs + 550);

                    await Task.Delay(previewMs, ct);

                    // Guard 3: Re-check window at point + structure-normalized drift guard (BEFORE moving the mouse cursor!)
                    if (!VerifyWindowAtPointUnchanged(zOrderAtDecision, px, py, out string postPreviewHwndReason))
                    {
                        Log($"click_point ({mx},{my}) aborted after preview: {postPreviewHwndReason}");
                        return TextOutcome(
                            $"Click at ({mx}, {my}) aborted safely before SendInput: {postPreviewHwndReason}",
                            isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                    }

                    if (_settings.EnableDriftGuard)
                    {
                        ScreenCaptureFrame baselineForDrift = matchedZoom?.ZoomFrame ?? decisionFrame;
                        var drift = await _screenCapture.EvaluatePreClickDriftAsync(baselineForDrift, px, py, ct);
                        if (!drift.IsStable)
                        {
                            // Prevent animated-region livelock: if layout itself didn't drift from baseline (DriftFromDecision <= 0.018)
                            // and ONLY ongoing inter-frame animation already aborted this exact spot twice, allow click.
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
                                    isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                            }

                            Log($"Proceeding with click \"{label}\" at ({mx},{my}) despite ongoing background animation (layout drift {drift.DriftFromDecision:P1} within tolerance).");
                        }
                    }

                    _motionAbortTracker = default;
                    _inputService.ReleaseCommonModifiers();
                    Log($"{modPrefix}{button}-click \"{label}\" at ({mx}, {my}) -> physical ({px}, {py})");
                    EmitActivity($"Clicking \"{Truncate(label, 40)}\"");
                    if (glideMs > 0)
                    {
                        var (curX, curY) = InputService.GetCurrentCursorPhysicalPosition();
                        _overlay.ShowCursorTrail(curX, curY, px, py);
                    }

                    await DispatchMouseClickAsync(button, px, py, modifiers, glideMs, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome(
                        $"Executed {modPrefix}{button}-click \"{label}\" at ({mx}, {my}) [physical ({px}, {py})]. {telemetry}",
                        isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
                }

                case "press_key":
                {
                    string key = GetOptionalString(input, "key") ?? string.Empty;
                    EmitState(AgentRunState.Typing, dryRun);
                    _overlay.ShowActionHud($"Key: {key}", dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would press key \"{key}\"");
                        await Task.Delay(220, ct);
                        return TextOutcome($"Dry Run (Overlay Only) active: skipped injecting key '{key}'.", isError: false, isDone: false, mutated: false);
                    }

                    if (SendGuardPolicy.IsSendKeyCombo(key))
                    {
                        var (enterAllowed, sendNote) = await CheckSendGuardAsync(key, $"Press key '{key}'", uiContext, ct);
                        if (!enterAllowed)
                        {
                            return TextOutcome(sendNote, isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
                    }

                    Log($"Pressing key \"{key}\"");
                    await _inputService.PressKeyAsync(key, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(150, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Pressed key '{key}'. {telemetry}", isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
                }

                case "scroll":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    string direction = GetOptionalString(input, "direction") ?? "down";
                    int amount = GetOptionalInt(input, "amount") ?? 3;
                    var (px, py) = scaleMap.ModelToPhysical(mx, my);

                    EmitState(AgentRunState.Scrolling, dryRun);
                    _overlay.ShowActionHud($"Scroll {direction} ×{amount}", dryRun ? OverlayAccent.DryRun : OverlayAccent.Scroll);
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
                        return TextOutcome(BuildDryRunResult("scroll", mx, my), isError: false, isDone: false, mutated: false);
                    }

                    Log($"Scrolling {direction} ×{amount} at ({mx}, {my})");
                    await _inputService.ScrollAsync(px, py, direction, amount, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Scrolled {direction} by {amount} notches at ({mx}, {my}). {telemetry}", isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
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
                    _overlay.ShowActionHud($"Drag: {label}", dryRun ? OverlayAccent.DryRun : OverlayAccent.Click);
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
                        await Task.Delay(220, ct);
                        return TextOutcome($"Dry Run (Overlay Only) active: previewed drag from ({sx}, {sy}) to ({ex}, {ey}).", isError: false, isDone: false, mutated: false);
                    }

                    if (_settings.EnableDriftGuard)
                    {
                        var drift = await _screenCapture.EvaluatePreClickDriftAsync(decisionFrame, psx, psy, ct);
                        if (!drift.IsStable)
                        {
                            Log($"Drift guard aborted drag \"{label}\": {drift.Reason}");
                            return TextOutcome($"Drag aborted safely before SendInput: {drift.Reason}", isError: true, isDone: false, mutated: true, requestFreshScreenshot: true);
                        }
                    }

                    Log($"Dragging \"{label}\" from ({sx}, {sy}) to ({ex}, {ey})");
                    await _inputService.DragAsync(psx, psy, pex, pey, ct);
                    _activeZoom = null;

                    var settle = await _screenCapture.WaitForUiSettleDetailedAsync(160, _settings.MaxSettleWaitMs, ct);
                    string telemetry = await FormatPostActionTelemetryAsync(settle, ct);
                    return TextOutcome($"Dragged from ({sx}, {sy}) to ({ex}, {ey}). {telemetry}", isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
                }

                case "draw_annotation":
                {
                    int mx = GetRequiredInt(input, "x");
                    int my = GetRequiredInt(input, "y");
                    int? mw = GetOptionalInt(input, "width");
                    int? mh = GetOptionalInt(input, "height");
                    int? fromMx = GetOptionalInt(input, "from_x");
                    int? fromMy = GetOptionalInt(input, "from_y");
                    string? rawStyle = GetOptionalString(input, "style");
                    string? rawColor = GetOptionalString(input, "color");
                    string label = GetOptionalString(input, "label") ?? "Highlight";
                    string? body = GetOptionalString(input, "body");
                    bool persist = GetOptionalBool(input, "persist") ?? false;
                    bool anchorToWindow = GetOptionalBool(input, "anchor_to_window") ?? true;
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1800, 400, 8000);

                    bool hasSize = mw.HasValue && mh.HasValue && mw.Value > 4 && mh.Value > 4;
                    AnnotationStyle style = ParseAnnotationStyle(rawStyle, hasSize, !string.IsNullOrWhiteSpace(body));
                    OverlayAccent accent = ParseAnnotationAccent(rawColor);

                    var (px, py) = scaleMap.ModelToPhysical(mx, my);
                    int pw = 0;
                    int ph = 0;
                    if (hasSize)
                    {
                        (pw, ph) = scaleMap.ModelSizeToPhysical(mw!.Value, mh!.Value);
                    }
                    else if (style is AnnotationStyle.Highlight or AnnotationStyle.Box or AnnotationStyle.Spotlight)
                    {
                        (pw, ph) = scaleMap.ModelSizeToPhysical(160, 48);
                    }

                    int? fromPx = null;
                    int? fromPy = null;
                    if (fromMx.HasValue && fromMy.HasValue)
                    {
                        (fromPx, fromPy) = scaleMap.ModelToPhysical(fromMx.Value, fromMy.Value);
                    }

                    IntPtr anchorHwnd = IntPtr.Zero;
                    if (persist && anchorToWindow)
                    {
                        int centerPx = px + Math.Max(0, pw) / 2;
                        int centerPy = py + Math.Max(0, ph) / 2;
                        anchorHwnd = ResolveAnnotationAnchorWindow(centerPx, centerPy, regionAnchorHwnd, decisionRootHwnd);
                    }
                    var spec = new AnnotationSpec(
                        Id: Guid.NewGuid().ToString("N"),
                        Style: style,
                        PhysicalX: px,
                        PhysicalY: py,
                        PhysicalWidth: pw,
                        PhysicalHeight: ph,
                        FromPhysicalX: fromPx,
                        FromPhysicalY: fromPy,
                        Label: label,
                        Body: body,
                        Accent: accent,
                        Persist: persist,
                        DurationMs: durationMs,
                        AnchorWindowHandle: anchorHwnd);

                    EmitState(AgentRunState.Annotating, dryRun);
                    _overlay.ShowAnnotation(spec);

                    Log(persist
                        ? $"Pinned {style} annotation \"{label}\" at ({mx}, {my}, {mw ?? 0}×{mh ?? 0})"
                        : $"Annotated {style} \"{label}\" at ({mx}, {my})");
                    EmitActivity(persist
                        ? $"Pinned highlight: \"{Truncate(label, 44)}\""
                        : $"Highlighted \"{Truncate(label, 44)}\"");

                    if (!persist)
                    {
                        await Task.Delay(Math.Min(durationMs, 450), ct);
                    }

                    string persistNote = persist
                        ? " (pinned on screen until cleared)"
                        : $" for {durationMs}ms";
                    return TextOutcome($"Drew {style.ToString().ToLowerInvariant()} annotation '{label}' at ({mx}, {my}){persistNote}.", isError: false, isDone: false, mutated: false);
                }

                case "clear_annotations":
                {
                    _overlay.ClearPersistentAnnotations();
                    Log("Cleared all pinned overlay annotations.");
                    EmitActivity("Cleared pinned highlights.");
                    return TextOutcome("Cleared all pinned annotations from the screen.", isError: false, isDone: false, mutated: false);
                }

                case "focus_window":
                {
                    string query = GetOptionalString(input, "query") ?? string.Empty;
                    EmitState(AgentRunState.Clicking, dryRun);
                    _overlay.ShowActionHud($"Switching to {Truncate(query, 32)}...", OverlayAccent.Click);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would focus window matching \"{query}\"");
                        EmitActivity($"Preview: switch to {Truncate(query, 32)}");
                        return TextOutcome($"Dry Run (Overlay Only) active: skipped focusing window '{query}'.", isError: false, isDone: false, mutated: false);
                    }

                    var focusRes = await _windowFocus.FocusWindowAsync(query, ct);
                    Log($"focus_window(\"{query}\"): {focusRes.Message}");
                    if (focusRes.Success)
                    {
                        EmitActivity($"Switched to {Truncate(query, 36)}.");
                    }
                    _activeZoom = null;
                    return TextOutcome(
                        focusRes.Message,
                        isError: !focusRes.Success,
                        isDone: false,
                        mutated: focusRes.Success,
                        requestFreshScreenshot: focusRes.Success,
                        focusedWindowHandle: focusRes.Success ? focusRes.Handle : IntPtr.Zero);
                }

                case "screenshot":
                {
                    string reason = GetOptionalString(input, "reason") ?? "Fresh frame requested";
                    _overlay.ShowActionHud("Capturing fresh view...", OverlayAccent.Annotation);
                    Log($"Fresh screenshot requested ({reason}).");
                    return TextOutcome("Capturing fresh screenshot.", isError: false, isDone: false, mutated: false, requestFreshScreenshot: true);
                }

                case "query_powershell":
                {
                    string command = GetOptionalString(input, "command") ?? string.Empty;
                    string reason = GetOptionalString(input, "reason") ?? "Inspecting files";
                    int timeoutSec = Math.Clamp(GetOptionalInt(input, "timeout_seconds") ?? 15, 5, 45);

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud(Truncate(reason, 48), OverlayAccent.Annotation);
                    EmitActivity($"{Truncate(reason, 60)}...");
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
                    return TextOutcome(body, isError: isErr, isDone: false, mutated: false);
                }

                case "recycle_files":
                {
                    var paths = GetOptionalStringList(input, "paths") ?? new List<string>();
                    string reason = GetOptionalString(input, "reason") ?? "Recycle files";
                    if (paths.Count == 0)
                    {
                        return TextOutcome("No paths provided to recycle_files.", isError: true, isDone: false, mutated: false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud($"Recycling {paths.Count} item(s): {reason}", OverlayAccent.Annotation);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would recycle {paths.Count} item(s) ({reason}): {Truncate(string.Join(", ", paths), 120)}");
                        return TextOutcome($"Dry Run (Overlay Only) active: would move {paths.Count} item(s) to the Recycle Bin.", isError: false, isDone: false, mutated: false);
                    }

                    Log($"Recycling {paths.Count} item(s) ({reason})...");
                    var res = await Task.Run(() => PowerShellSafety.RecyclePaths(paths), ct);
                    Log($"Recycled {res.Recycled.Count}, rejected {res.Rejected.Count}, failed {res.Failed.Count}.");
                    if (res.Recycled.Count > 0)
                    {
                        EmitActivity($"Moved {res.Recycled.Count} {(res.Recycled.Count == 1 ? "item" : "items")} to the Recycle Bin.");
                    }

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
                    return TextOutcome(string.Join("\n", lines), isError: isErr, isDone: false, mutated: false);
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
                        return TextOutcome("PowerShell command was empty.", isError: true, isDone: false, mutated: false);
                    }

                    EmitState(AgentRunState.RunningCommand, dryRun);
                    _overlay.ShowActionHud($"Awaiting approval: {reason}", OverlayAccent.DryRun);

                    if (dryRun)
                    {
                        Log($"[DRY RUN] Would request approval & run mutating PowerShell ({reason}): {Truncate(command.Replace('\n', ' '), 120)}");
                        return TextOutcome($"Dry Run (Overlay Only) active: skipped mutating PowerShell command ({reason}).", isError: false, isDone: false, mutated: false);
                    }

                    if (_approvalService is null)
                    {
                        Log($"Denied mutating PowerShell ({reason}): no interactive approval service configured.");
                        return TextOutcome("Action denied: interactive approval service is not available.", isError: true, isDone: false, mutated: false);
                    }

                    Log($"Awaiting user approval for mutating PowerShell ({reason})...");
                    EmitActivity($"Waiting for your approval: {Truncate(reason, 56)}");
                    var decision = await _approvalService.RequestApprovalAsync(
                        new ApprovalRequest(
                            Title: "Review command before running",
                            RawCommand: command,
                            Reason: reason,
                            TargetPaths: targetPaths,
                            IsReversible: reversible,
                            TimeoutSeconds: _settings.ApprovalTimeoutSeconds),
                        ct);

                    if (!decision.Approved)
                    {
                        Log($"Mutating PowerShell DENIED ({decision.Source}).");
                        EmitActivity("Action cancelled.");
                        return TextOutcome($"User denied the mutating PowerShell command ({decision.Source}). Do not retry without changing approach or asking.", isError: true, isDone: false, mutated: false);
                    }

                    _overlay.ShowActionHud(Truncate(reason, 48), OverlayAccent.Annotation);
                    EmitActivity($"Running approved action: {Truncate(reason, 56)}");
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
                    return TextOutcome(body, isError: isErr, isDone: false, mutated: true);
                }

                case "wait":
                {
                    int durationMs = Math.Clamp(GetOptionalInt(input, "duration_ms") ?? 1000, 200, 5000);
                    string reason = GetOptionalString(input, "reason") ?? "UI update";
                    EmitState(AgentRunState.Waiting, dryRun);
                    _overlay.ShowActionHud($"Waiting: {reason}", OverlayAccent.Annotation);
                    Log($"Waiting {durationMs}ms ({reason})");
                    await Task.Delay(durationMs, ct);
                    return TextOutcome($"Waited {durationMs}ms.", isError: false, isDone: false, mutated: true, requestFreshScreenshot: true);
                }

                case "done":
                {
                    string summary = GetOptionalString(input, "summary") ?? "Task complete.";
                    Log($"Done: {summary}");
                    EmitActivity(summary);
                    _overlay.HideActionHud();
                    _overlay.ShowToast(
                        dryRun ? "Preview Complete" : "Done",
                        summary,
                        dryRun ? OverlayAccent.DryRun : OverlayAccent.TypeOrKey,
                        durationMs: 5000);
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

        _overlay.ShowActionHud($"Confirm send in {Truncate(matchedContext, 36)}", OverlayAccent.DryRun);
        EmitActivity($"Waiting for your confirmation to send in {Truncate(matchedContext, 40)}...");
        Log($"Send guard triggered for '{keyCombo}' in {matchedContext}; awaiting user approval...");

        var decision = await _approvalService.RequestApprovalAsync(
            new ApprovalRequest(
                Title: "Confirm before sending",
                RawCommand: $"{actionDescription}\nApp: {matchedContext}",
                Reason: $"This will send a message or email in {matchedContext}.",
                TargetPaths: [matchedContext],
                IsReversible: false,
                TimeoutSeconds: _settings.SendGuardTimeoutSeconds),
            ct);

        if (!decision.Approved)
        {
            Log($"Send guard DENIED '{keyCombo}' in {matchedContext} ({decision.Source}).");
            EmitActivity("Send cancelled — left as a draft.");
            return (false, $"User denied '{keyCombo}' to send inside {matchedContext} ({decision.Source}). Leave it as a draft or ask the user.");
        }

        Log($"Send guard APPROVED '{keyCombo}' in {matchedContext} ({decision.Source}).");
        return (true, string.Empty);
    }

    private static IntPtr ResolveAnnotationAnchorWindow(
        int physicalCenterX,
        int physicalCenterY,
        IntPtr regionAnchorHwnd,
        IntPtr decisionRootHwnd)
    {
        uint selfPid = (uint)Environment.ProcessId;
        IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = physicalCenterX, Y = physicalCenterY });
        if (hit != IntPtr.Zero)
        {
            IntPtr root = NativeMethods.GetRootWindow(hit);
            if (root != IntPtr.Zero && NativeMethods.IsWindowVisible(root) && !NativeMethods.IsIconic(root))
            {
                NativeMethods.GetWindowThreadProcessId(root, out uint pid);
                if (pid != 0 && pid != selfPid)
                {
                    return root;
                }
            }
        }

        if (regionAnchorHwnd != IntPtr.Zero && NativeMethods.IsWindow(regionAnchorHwnd) && !NativeMethods.IsIconic(regionAnchorHwnd))
        {
            return regionAnchorHwnd;
        }

        return decisionRootHwnd;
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

    private async Task DispatchMouseClickAsync(
        string button,
        int physicalX,
        int physicalY,
        IReadOnlyList<string>? modifiers,
        int glideMs,
        CancellationToken ct)
    {
        if (button == "double")
        {
            await _inputService.DoubleClickAsync(physicalX, physicalY, ct, glideMs);
        }
        else if (button == "right")
        {
            await _inputService.RightClickAsync(physicalX, physicalY, ct, glideMs);
        }
        else
        {
            await _inputService.LeftClickAsync(physicalX, physicalY, ct, modifiers, glideMs);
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

    private static ToolExecutionOutcome TextOutcome(
        string text,
        bool isError,
        bool isDone,
        bool mutated,
        bool requestFreshScreenshot = false,
        IntPtr focusedWindowHandle = default) =>
        new(JsonValue.Create(text)!, isError, isDone, mutated, requestFreshScreenshot, focusedWindowHandle);

    private static ToolExecutionOutcome ImageAndTextOutcome(string text, string base64Jpeg, bool isError)
    {
        var contentArr = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            },
            BuildImageBlock(base64Jpeg)
        };

        // Zoom does not mutate the OS screen and keeps the current turn's zoom region active for the next turn.
        return new ToolExecutionOutcome(contentArr, isError, IsDone: false, MutatedOrInvalidatedScreen: true, RequestFreshScreenshot: false);
    }

    private static void AttachObservationToToolResult(JsonObject toolResultObj, string observationText, string? base64Jpeg)
    {
        if (toolResultObj["content"] is JsonArray existingArr)
        {
            existingArr.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = observationText
            });

            if (!string.IsNullOrEmpty(base64Jpeg))
            {
                existingArr.Add(BuildImageBlock(base64Jpeg));
            }

            return;
        }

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
            {ClaudeAgentClient.UiaSnapshotBlockPrefix}{uiContext.SnapshotId} — scaled to {dims}]
            {uiContext.ToCompactJson()}
            """;
    }

    private static string BuildDryRunResult(string toolName, int mx, int my) =>
        $"Dry Run (Overlay Only) active: drew target highlight for {toolName} at ({mx}, {my}) on the transparent overlay without injecting OS input, so the screen state did not change. Call done if your visual preview is complete, or preview the next target.";

    private void Log(string message) => LogMessage?.Invoke(message);

    private void EmitActivity(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            ActivityMessage?.Invoke(message);
        }
    }

    public static AnnotationStyle ParseAnnotationStyle(string? rawStyle, bool hasSize, bool hasBody)
    {
        if (!string.IsNullOrWhiteSpace(rawStyle))
        {
            return rawStyle.Trim().ToLowerInvariant() switch
            {
                "highlight" => AnnotationStyle.Highlight,
                "box" => AnnotationStyle.Box,
                "arrow" => AnnotationStyle.Arrow,
                "callout" => AnnotationStyle.Callout,
                "spotlight" => AnnotationStyle.Spotlight,
                "target" => AnnotationStyle.Target,
                _ => hasBody ? AnnotationStyle.Callout : hasSize ? AnnotationStyle.Box : AnnotationStyle.Target
            };
        }

        if (hasBody)
        {
            return AnnotationStyle.Callout;
        }

        return hasSize ? AnnotationStyle.Box : AnnotationStyle.Target;
    }

    public static OverlayAccent ParseAnnotationAccent(string? rawColor) =>
        (rawColor ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "amber" or "yellow" => OverlayAccent.DoubleClick,
            "emerald" or "green" => OverlayAccent.TypeOrKey,
            "violet" or "purple" => OverlayAccent.RightClick,
            "orange" or "rose" or "red" => OverlayAccent.DryRun,
            "blue" or "sky" => OverlayAccent.Click,
            _ => OverlayAccent.Annotation
        };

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
