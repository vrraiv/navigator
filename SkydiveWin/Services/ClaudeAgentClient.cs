using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace SkydiveWin.Services;

public sealed record ClaudeToolCall(
    string Id,
    string Name,
    JsonObject Input);

public sealed record ClaudeTurnResponse(
    string StopReason,
    List<string> TextBlocks,
    List<ClaudeToolCall> ToolCalls,
    JsonArray RawAssistantContent,
    long InputTokens,
    long OutputTokens,
    long CacheCreationInputTokens,
    long CacheReadInputTokens);

/// <summary>
/// Client for the Anthropic Messages API (/v1/messages) supporting element-grounded + vision-verified
/// desktop tools, single-action-per-frame enforcement, append-only history, server-side context editing
/// (context-management-2025-06-27), configurable effort, and ephemeral prompt caching.
/// </summary>
public sealed class ClaudeAgentClient : IDisposable
{
    public const string UiaSnapshotBlockPrefix = "[UIA_SNAPSHOT #";

    private const string MessagesEndpoint = "https://api.anthropic.com/v1/messages";
    private const string AnthropicVersion = "2023-06-01";
    public const string ContextManagementBeta = "context-management-2025-06-27";

    private readonly HttpClient _httpClient;
    private readonly bool _disposeClient;

    public ClaudeAgentClient(HttpMessageHandler? customHandler = null)
    {
        _httpClient = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(90) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        _disposeClient = true;
    }

    public async Task<ClaudeTurnResponse> SendTurnAsync(
        string apiKey,
        string model,
        IReadOnlyList<JsonObject> conversationHistory,
        int modelWidth,
        int modelHeight,
        string? effort,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "ANTHROPIC_API_KEY is missing. Set the ANTHROPIC_API_KEY environment variable before starting.");
        }

        var messagesArray = BuildAppendOnlyMessagesArray(conversationHistory);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 8192,
            ["tool_choice"] = new JsonObject
            {
                ["type"] = "auto",
                ["disable_parallel_tool_use"] = true
            },
            ["system"] = BuildCachedSystemBlocks(modelWidth, modelHeight),
            ["tools"] = BuildCachedToolsArray(modelWidth, modelHeight),
            ["messages"] = messagesArray,
            ["context_management"] = BuildContextManagementConfig()
        };

        if (!string.IsNullOrWhiteSpace(effort))
        {
            payload["output_config"] = new JsonObject
            {
                ["effort"] = effort.Trim().ToLowerInvariant()
            };
        }

        string requestJson = payload.ToJsonString();

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint);
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
            request.Headers.TryAddWithoutValidation("anthropic-beta", ContextManagementBeta);
            request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return ParseMessagesResponse(responseBody);
            }

            bool transient = response.StatusCode is HttpStatusCode.TooManyRequests
                          || (int)response.StatusCode == 529
                          || (int)response.StatusCode >= 500;

            if (transient && attempt == 1)
            {
                await Task.Delay(1200, cancellationToken);
                continue;
            }

            string errorDetail = TryExtractApiErrorMessage(responseBody);
            throw new HttpRequestException(
                $"Anthropic API HTTP {(int)response.StatusCode} ({response.StatusCode}): {errorDetail}");
        }

        throw new InvalidOperationException("Unexpected exit from Anthropic API retry loop.");
    }

    public static JsonObject BuildContextManagementConfig() =>
        new()
        {
            ["edits"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "clear_tool_uses_20250919",
                    ["trigger"] = new JsonObject
                    {
                        ["type"] = "input_tokens",
                        ["value"] = 30000
                    },
                    ["keep"] = new JsonObject
                    {
                        ["type"] = "tool_uses",
                        ["value"] = 3
                    },
                    ["clear_at_least"] = new JsonObject
                    {
                        ["type"] = "input_tokens",
                        ["value"] = 8000
                    }
                }
            }
        };

    public static JsonArray BuildCachedSystemBlocks(int modelWidth, int modelHeight)
    {
        string dims = $"{modelWidth}x{modelHeight}";
        string systemText = $"""
            You are Navigator, a high-precision native Windows desktop agent inspired by Skydive.
            Accuracy and safety strictly trump speed: a misclick on a dynamic web page or desktop app can trigger unintended actions.

            Each turn gives you:
            - A {dims} screenshot of the primary display with origin (0, 0) at top-left (x in [0..{modelWidth}], y in [0..{modelHeight}]), or a note that the screen was unchanged since the prior image.
            - A snapshot-versioned Windows UI Automation (UIA) JSON object (`snapshotId`, `windowTitle`, `processName`, `focused`, and `elements`), where every element has an integer `id`, `name`, `controlType`, optional `role` / `container`, and `(x, y, width, height)` in the exact same {dims} coordinate space as the screenshot.

            Precision & Safety Rules:
            1. PREFER ELEMENT-ID TOOLS OVER RAW COORDINATES: Whenever your target button, link, tab, menu item, or text field appears in the current turn's UIA `elements` list, ALWAYS prefer `click_element` or `type_into_element` using that turn's `element_id` and `snapshot_id`. These tools re-query live coordinates at click time (tracking sliding modals automatically), check for popup occlusion, and verify keyboard focus before typing a single character.
            2. NEVER BLIND-TYPE WITHOUT VERIFIED FOCUS:
               - To focus an input and type into it, call `type_into_element(element_id, snapshot_id, text, commit)`.
               - For web forms and email compose dialogs (e.g., Gmail "To" -> "Subject" -> "Message Body"), prefer `commit: "tab"` (or `"enter"` when committing an autocomplete chip, followed by `Tab`). Keyboard `Tab` traversal avoids floating autocomplete dropdowns covering the next field and avoids layout-shift misclicks.
               - Once a field is already reported as `focused` (for example after `Tab`), use `type_text(text, expected_focus, commit)` — which verifies focus matches `expected_focus` before typing.
               - If an autocomplete dropdown or popup is occluding the next field, commit or dismiss it (`Enter`, `Tab`, or `Escape` via `press_key`) rather than clicking through it.
            3. RAW PIXEL CLICKS & 1:1 ZOOM:
               - Use `click_point(x, y, label)` only when the target control is NOT in the UIA `elements` list. Always include a short 2-4 word `label` for the transparent screen overlay.
               - When targeting tiny, crowded, or unindexed controls in a browser or app, call `zoom(x, y)` first (or respond to Navigator's automatic Smart Zoom 1:1 crop) and read the exact full-screen model `(x, y)` coordinates off the outer border ruler ticks.
            4. SHORTCUTS, WINDOWS & BULK OPS:
               - Use `focus_window` to restore and bring an existing app window to the front instead of hunting on the taskbar, and use `press_key` for reliable shortcuts (`Ctrl+L`, `Ctrl+T`, `Win`).
               - For multi-item GUI selection, use `click_element` / `click_point` with `modifiers` (`["Shift"]` or `["Ctrl"]`) or `drag`.
               - For bulk file, folder, shortcut, or system tasks, use the structured PowerShell/file tools instead of opening dozens of GUI dialogs:
                 * Use `query_powershell` for read-only inspection (full PowerShell cmdlet names — no aliases, no .NET static/method calls; `$DesktopPath`, `$PublicDesktopPath`, `$DocumentsPath`, `$DownloadsPath` and helpers `Get-DesktopShortcuts` / `Get-ShortcutInfo` are preloaded).
                 * Use `recycle_files` to move unwanted files or shortcuts safely to the Windows Recycle Bin (always prefer this over `run_powershell_mutate` when deleting user files/shortcuts).
                 * Use `run_powershell_mutate` ONLY for mutating scripts that cannot be done via `recycle_files`; it always prompts the user for explicit approval.
            5. VISUAL ANNOTATIONS & SELECTED AREAS:
               - Call `screenshot` if a screenshot was omitted as unchanged and you explicitly need a fresh image.
               - Use `draw_annotation` when asked to highlight, point out, spotlight, or explain anything on screen (documents, tables, charts, images, UI controls) without clicking. Set `persist: true` so visual highlights, arrows, spotlights, or floating `callout` summary cards stay pinned on screen after you finish until the user clears them. Call `clear_annotations` when asked to remove pinned highlights.
               - When the user selected a specific screen area, you also receive a crisp high-resolution crop of that region with its full-screen coordinate bounds — use it to read fine details and place annotations accurately in full-screen {dims} coordinates.
            6. Call `done` with a concise, plain-English summary (no internal tool names, pixel coordinates, or technical IDs) as soon as the user's instruction is satisfied, or stop and explain if an unauthorized sensitive confirmation (passwords, payments, sending external messages unless requested, irreversible deletions) is encountered.
            """;

        return new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = systemText,
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
            }
        };
    }

    public static JsonArray BuildCachedToolsArray(int modelWidth, int modelHeight)
    {
        string dims = $"{modelWidth}x{modelHeight}";

        var modifierSchema = new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("Shift", "Ctrl", "Alt")
            },
            ["description"] = "Optional modifier keys held during the click."
        };

        var buttonSchema = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray("left", "double", "right"),
            ["description"] = "Mouse click type (default 'left')."
        };

        var commitSchema = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray("none", "enter", "tab"),
            ["description"] = "Optional key pressed after typing ('tab' advances to next form field; 'enter' submits/commits; default 'none')."
        };

        return new JsonArray
        {
            CreateTool(
                "click_element",
                "Click a UI Automation element from the current turn's snapshot by element_id. Re-queries live bounding box at click time and checks for popup occlusion.",
                new JsonObject
                {
                    ["element_id"] = IntProp("Element 'id' from the current turn's UIA elements list."),
                    ["snapshot_id"] = IntProp("The 'snapshotId' of the current turn's UIA snapshot."),
                    ["button"] = JsonNode.Parse(buttonSchema.ToJsonString())!,
                    ["modifiers"] = JsonNode.Parse(modifierSchema.ToJsonString())!
                },
                required: ["element_id", "snapshot_id"]),

            CreateTool(
                "type_into_element",
                "Click an editable UIA element by element_id, verify keyboard focus actually landed on that element (sending zero keystrokes if occluded or mis-focused), type text, and optionally press Tab or Enter.",
                new JsonObject
                {
                    ["element_id"] = IntProp("Editable element 'id' from the current turn's UIA elements list."),
                    ["snapshot_id"] = IntProp("The 'snapshotId' of the current turn's UIA snapshot."),
                    ["text"] = StringProp("Exact text to enter."),
                    ["mode"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("append", "replace"),
                        ["description"] = "'append' types at current cursor; 'replace' selects all and clears after focus is verified (default 'append')."
                    },
                    ["commit"] = JsonNode.Parse(commitSchema.ToJsonString())!
                },
                required: ["element_id", "snapshot_id", "text"]),

            CreateTool(
                "type_text",
                "Type text into the ALREADY-focused editable control without moving or clicking the mouse. Refuses safely if current focus is not editable or does not match expected_focus.",
                new JsonObject
                {
                    ["text"] = StringProp("Exact text to type."),
                    ["expected_focus"] = StringProp("Expected name or role substring of the currently focused input (e.g., 'Subject', 'Message Body', 'Address')."),
                    ["commit"] = JsonNode.Parse(commitSchema.ToJsonString())!
                },
                required: ["text"]),

            CreateTool(
                "click_point",
                $"Fallback coordinate click at (x, y) in {dims} screenshot space when the target is not in the UIA elements list. Protected by drift guard and Smart Zoom 1:1 crop verification on small/unindexed targets.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate in {dims} screenshot space."),
                    ["y"] = IntProp($"Y coordinate in {dims} screenshot space."),
                    ["label"] = StringProp("Short description of the target control (2-5 words)."),
                    ["button"] = JsonNode.Parse(buttonSchema.ToJsonString())!,
                    ["modifiers"] = JsonNode.Parse(modifierSchema.ToJsonString())!
                },
                required: ["x", "y", "label"]),

            CreateTool(
                "zoom",
                $"Inspect a 1:1 native physical-pixel crop centered around ({dims}) model (x, y) with outer margin coordinate rulers (no input injected). Use to pinpoint exact coordinates on dense or unindexed web/app UIs.",
                new JsonObject
                {
                    ["x"] = IntProp($"Center X coordinate in {dims} screenshot space."),
                    ["y"] = IntProp($"Center Y coordinate in {dims} screenshot space."),
                    ["width"] = IntProp("Optional native physical crop width in pixels (240-1000, default 640)."),
                    ["height"] = IntProp("Optional native physical crop height in pixels (160-700, default 400).")
                },
                required: ["x", "y"]),

            CreateTool(
                "press_key",
                "Press a key or keyboard shortcut chord such as 'Tab', 'Enter', 'Escape', 'Ctrl+L', 'Ctrl+T', 'Ctrl+C', or 'Win'. Reports the resulting focused element.",
                new JsonObject
                {
                    ["key"] = StringProp("Key name or '+'-separated key combo.")
                },
                required: ["key"]),

            CreateTool(
                "scroll",
                $"Scroll the mouse wheel at (x, y) in {dims} screenshot coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate in {dims} space to hover while scrolling."),
                    ["y"] = IntProp($"Y coordinate in {dims} space to hover while scrolling."),
                    ["direction"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("up", "down", "left", "right"),
                        ["description"] = "Scroll direction."
                    },
                    ["amount"] = IntProp("Number of wheel notches (1-15, default 3).")
                },
                required: ["x", "y", "direction"]),

            CreateTool(
                "drag",
                $"Click and drag with the left mouse button from (start_x, start_y) to (end_x, end_y) in {dims} screenshot coordinates.",
                new JsonObject
                {
                    ["start_x"] = IntProp($"Start X coordinate in {dims} space."),
                    ["start_y"] = IntProp($"Start Y coordinate in {dims} space."),
                    ["end_x"] = IntProp($"End X coordinate in {dims} space."),
                    ["end_y"] = IntProp($"End Y coordinate in {dims} space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["start_x", "start_y", "end_x", "end_y"]),

            CreateTool(
                "draw_annotation",
                $"Draw a click-through visual highlight, box, arrow, spotlight cutout, or floating callout card on the user's screen in {dims} space without injecting mouse or keyboard input. Set persist=true so highlights stay pinned on screen until dismissed.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate (top-left for box/highlight/spotlight/callout, or tip point for target/arrow) in {dims} space."),
                    ["y"] = IntProp($"Y coordinate (top-left for box/highlight/spotlight/callout, or tip point for target/arrow) in {dims} space."),
                    ["width"] = IntProp($"Optional region width in {dims} space (recommended for box, highlight, spotlight, callout)."),
                    ["height"] = IntProp($"Optional region height in {dims} space (recommended for box, highlight, spotlight, callout)."),
                    ["from_x"] = IntProp($"Optional arrow tail X coordinate in {dims} space (used when style='arrow')."),
                    ["from_y"] = IntProp($"Optional arrow tail Y coordinate in {dims} space (used when style='arrow')."),
                    ["style"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("target", "box", "highlight", "arrow", "callout", "spotlight"),
                        ["description"] = "Visual style: 'highlight' (translucent highlighter wash), 'box' (outline), 'arrow' (pointer from from_x/from_y to x/y), 'callout' (floating summary card with body), 'spotlight' (dim outside region), or 'target' (ring)."
                    },
                    ["color"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("cyan", "amber", "emerald", "violet", "orange"),
                        ["description"] = "Optional highlight accent color (default 'cyan')."
                    },
                    ["label"] = StringProp("Short title or label displayed with the annotation."),
                    ["body"] = StringProp("Optional plain-English explanation or summary shown inside a 'callout' card."),
                    ["persist"] = BoolProp("If true, pins this annotation on screen (tracking window movement) until the user clicks Clear or presses Ctrl+Shift+C."),
                    ["anchor_to_window"] = BoolProp("When persist=true, anchors the annotation to the active window so it moves/hides with it (default true)."),
                    ["duration_ms"] = IntProp("Display duration in milliseconds when persist=false (default 1800).")
                },
                required: ["x", "y", "label"]),

            CreateTool(
                "clear_annotations",
                "Clear all pinned visual highlights, arrows, spotlights, and callout cards currently displayed on screen.",
                new JsonObject(),
                required: []),

            CreateTool(
                "focus_window",
                "Restore (if minimized) and focus an existing desktop window matching a title or process name (e.g. 'Spotify', 'Chrome', 'PowerShell'). Verifies foreground focus.",
                new JsonObject
                {
                    ["query"] = StringProp("Window title or process name substring to match.")
                },
                required: ["query"]),

            CreateTool(
                "screenshot",
                "Force a fresh screenshot of the primary display in the next observation even if pixel diff is below the auto-skip threshold.",
                new JsonObject
                {
                    ["reason"] = StringProp("Optional short reason for requesting a fresh screenshot.")
                },
                required: []),

            CreateTool(
                "query_powershell",
                "Run an AST-validated, read-only PowerShell inspection query (allowlisted Get-*/Select-*/Where-*/Sort-*/Format-* cmdlets plus Get-DesktopShortcuts and Get-ShortcutInfo; no aliases, no .NET calls, no redirection, no credential paths). Pre-bound variables: $DesktopPath, $PublicDesktopPath, $DocumentsPath, $DownloadsPath.",
                new JsonObject
                {
                    ["command"] = StringProp("Read-only PowerShell query using full cmdlet names."),
                    ["reason"] = StringProp("Short explanation of what is being inspected."),
                    ["timeout_seconds"] = IntProp("Optional timeout in seconds (5-45, default 15).")
                },
                required: ["command", "reason"]),

            CreateTool(
                "recycle_files",
                "Safely move one or more files or folders to the Windows Recycle Bin (recoverable, never permanent delete). Always prefer this over run_powershell_mutate when deleting user files or shortcuts.",
                new JsonObject
                {
                    ["paths"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Absolute paths of files or folders to move to the Recycle Bin."
                    },
                    ["reason"] = StringProp("Short explanation of why these items are being recycled.")
                },
                required: ["paths", "reason"]),

            CreateTool(
                "run_powershell_mutate",
                "Run a mutating PowerShell script after explicit user approval via the overlay confirmation card. Always include target_paths and reversible metadata accurately.",
                new JsonObject
                {
                    ["command"] = StringProp("Exact PowerShell command to execute if approved."),
                    ["reason"] = StringProp("Short explanation of what the command will modify."),
                    ["target_paths"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Paths or resources affected by this mutation."
                    },
                    ["reversible"] = BoolProp("True only if the operation can be cleanly undone."),
                    ["timeout_seconds"] = IntProp("Optional timeout in seconds (5-45, default 15).")
                },
                required: ["command", "reason", "reversible"]),

            CreateTool(
                "wait",
                "Pause briefly to allow an application, animation, or page to finish loading.",
                new JsonObject
                {
                    ["duration_ms"] = IntProp("Duration to wait in milliseconds (200-5000, default 1000)."),
                    ["reason"] = StringProp("Brief reason for waiting.")
                },
                required: []),

            CreateTool(
                "done",
                "Finish the task and report a concise summary to the user.",
                new JsonObject
                {
                    ["summary"] = StringProp("Concise summary of what was completed or found.")
                },
                required: ["summary"],
                cacheEphemeral: true)
        };
    }

    /// <summary>
    /// Clones conversation history strictly append-only (no rewriting of earlier turns) so Claude 5.x
    /// signed thinking blocks and prompt caches remain valid across turns; adds one moving ephemeral
    /// cache breakpoint on the last content block of the newest user message so the growing prefix caches.
    /// Server-side context_management (clear_tool_uses_20250919) trims stale tool_results and zoom images.
    /// </summary>
    private static JsonArray BuildAppendOnlyMessagesArray(IReadOnlyList<JsonObject> history)
    {
        var output = new JsonArray();
        int lastUserIdx = -1;

        for (int i = 0; i < history.Count; i++)
        {
            var clone = JsonNode.Parse(history[i].ToJsonString())!.AsObject();
            output.Add(clone);
            if (clone["role"]?.GetValue<string>() == "user")
            {
                lastUserIdx = i;
            }
        }

        if (lastUserIdx >= 0 && output[lastUserIdx] is JsonObject lastUser)
        {
            if (lastUser["content"] is JsonArray contentArr && contentArr.Count > 0 && contentArr[^1] is JsonObject lastBlock)
            {
                lastBlock["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            }
        }

        return output;
    }

    private static ClaudeTurnResponse ParseMessagesResponse(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException("Empty JSON response from Anthropic API.");

        string stopReason = root["stop_reason"]?.GetValue<string>() ?? "end_turn";

        long inputTokens = 0;
        long outputTokens = 0;
        long cacheCreationTokens = 0;
        long cacheReadTokens = 0;

        if (root["usage"] is JsonObject usage)
        {
            inputTokens = usage["input_tokens"]?.GetValue<long>() ?? 0;
            outputTokens = usage["output_tokens"]?.GetValue<long>() ?? 0;
            cacheCreationTokens = usage["cache_creation_input_tokens"]?.GetValue<long>() ?? 0;
            cacheReadTokens = usage["cache_read_input_tokens"]?.GetValue<long>() ?? 0;
        }

        var textBlocks = new List<string>();
        var toolCalls = new List<ClaudeToolCall>();
        var rawContentClone = new JsonArray();

        if (root["content"] is JsonArray contentArray)
        {
            foreach (var item in contentArray)
            {
                if (item is not JsonObject block)
                {
                    continue;
                }

                string? type = block["type"]?.GetValue<string>();

                // Preserve thinking / redacted_thinking blocks verbatim because history is append-only.
                if (type is "thinking" or "redacted_thinking")
                {
                    rawContentClone.Add(JsonNode.Parse(block.ToJsonString())!.AsObject());
                }
                else if (type == "text")
                {
                    string? text = block["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        rawContentClone.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = text
                        });
                        textBlocks.Add(text.Trim());
                    }
                }
                else if (type == "tool_use")
                {
                    string id = block["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                    string name = block["name"]?.GetValue<string>() ?? string.Empty;
                    JsonObject inputObj = block["input"] is JsonObject inp
                        ? JsonNode.Parse(inp.ToJsonString())!.AsObject()
                        : new JsonObject();

                    rawContentClone.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = id,
                        ["name"] = name,
                        ["input"] = JsonNode.Parse(inputObj.ToJsonString())!.AsObject()
                    });

                    toolCalls.Add(new ClaudeToolCall(id, name, inputObj));
                }
            }
        }

        return new ClaudeTurnResponse(
            stopReason,
            textBlocks,
            toolCalls,
            rawContentClone,
            inputTokens,
            outputTokens,
            cacheCreationTokens,
            cacheReadTokens);
    }

    private static string TryExtractApiErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "No response body.";
        }

        try
        {
            var root = JsonNode.Parse(body)?.AsObject();
            if (root?["error"] is JsonObject err)
            {
                string? type = err["type"]?.GetValue<string>();
                string? msg = err["message"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    return string.IsNullOrWhiteSpace(type) ? msg : $"{type}: {msg}";
                }
            }
        }
        catch
        {
            // Fall back to truncated raw body.
        }

        return body.Length > 260 ? body[..260] + "..." : body;
    }

    private static JsonObject CreateTool(
        string name,
        string description,
        JsonObject properties,
        string[] required,
        bool cacheEphemeral = false)
    {
        var reqArray = new JsonArray();
        foreach (string r in required)
        {
            reqArray.Add(r);
        }

        var tool = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["input_schema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = reqArray
            }
        };

        if (cacheEphemeral)
        {
            tool["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }

        return tool;
    }

    private static JsonObject IntProp(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject StringProp(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject BoolProp(string description) =>
        new() { ["type"] = "boolean", ["description"] = description };

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }
}
