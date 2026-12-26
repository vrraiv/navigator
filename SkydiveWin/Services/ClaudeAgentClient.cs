using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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
/// Lightweight client for the Anthropic Messages API (/v1/messages) supporting
/// element-grounded + vision-verified desktop tools, single-action-per-frame enforcement,
/// stale-snapshot/image token pruning, and ephemeral prompt caching.
/// </summary>
public sealed class ClaudeAgentClient : IDisposable
{
    public const string UiaSnapshotBlockPrefix = "[UIA_SNAPSHOT #";

    private const string MessagesEndpoint = "https://api.anthropic.com/v1/messages";
    private const string AnthropicVersion = "2023-06-01";

    private static readonly string SystemPromptText = """
        You are Navigator, a high-precision native Windows desktop agent inspired by Skydive.
        Accuracy and safety strictly trump speed: a misclick on a dynamic web page or desktop app can trigger unintended actions.

        Each turn gives you:
        - A screenshot of the primary display with origin (0, 0) at top-left (exact model dimensions are stated each turn).
        - A snapshot-versioned Windows UI Automation (UIA) JSON object (`snapshotId`, `windowTitle`, `processName`, `focused`, and `elements`), where every element has an integer `id`, `name`, `controlType`, optional `role` / `container`, and `(x, y, width, height)` in the exact same coordinate space as the screenshot.

        Precision & Safety Rules:
        1. PREFER ELEMENT-ID TOOLS OVER RAW COORDINATES: Whenever your target button, link, tab, menu item, or text field appears in the current turn's UIA `elements` list, ALWAYS prefer `click_element` or `type_into_element` using that turn's `element_id` and `snapshot_id`. These tools re-query live coordinates at click time (tracking sliding modals automatically), check for popup occlusion, and verify keyboard focus before typing a single character.
        2. NEVER BLIND-TYPE WITHOUT VERIFIED FOCUS:
           - To focus an input and type into it, call `type_into_element(element_id, snapshot_id, text, commit)`.
           - For web forms and email compose dialogs (e.g., Gmail "To" -> "Subject" -> "Message Body"), prefer `commit: "tab"` (or `"enter"` when committing an autocomplete chip, followed by `Tab`). Keyboard `Tab` traversal avoids floating autocomplete dropdowns covering the next field and avoids layout-shift misclicks.
           - Once a field is already reported as `focused` (for example after `Tab`), use `type_text(text, expected_focus, commit)` — which verifies focus matches `expected_focus` before typing.
           - If an autocomplete dropdown or popup is occluding the next field, commit or dismiss it (`Enter`, `Tab`, or `Escape` via `press_key`) rather than clicking through it.
        3. RAW PIXEL CLICKS & 1:1 ZOOM:
           - Use `click_point(x, y, label)` only when the target control is NOT in the UIA `elements` list.
           - When targeting tiny, crowded, or unindexed controls in a browser or app, call `zoom(x, y)` first (or respond to Navigator's automatic Smart Zoom 1:1 crop) and read the exact full-screen model `(x, y)` coordinates off the outer border ruler ticks.
        4. SHORTCUTS & BULK OPS:
           - Use `press_key` for reliable shortcuts (`Ctrl+L` for browser address bar, `Ctrl+T` for new tab, `Win` to search/launch apps).
           - For multi-item GUI selection, use `click_element` / `click_point` with `modifiers` (`["Shift"]` or `["Ctrl"]`) or `drag`.
           - For bulk file, folder, or shortcut inspection/cleanup, prefer `run_powershell` (moving deleted files safely to the Recycle Bin via `[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($path, 'OnlyErrorDialogs', 'SendToRecycleBin')` unless permanent deletion was requested).
        5. Call `done` with a concise summary once the user's goal is achieved, or stop and explain if an unauthorized sensitive confirmation (passwords, payments, sending external messages unless requested, irreversible deletions) is encountered.
        """;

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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "ANTHROPIC_API_KEY is missing. Set the ANTHROPIC_API_KEY environment variable before starting.");
        }

        var prunedMessages = BuildTokenPrunedMessagesArray(conversationHistory, keepRecentScreenshots: 2);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 4096,
            ["tool_choice"] = new JsonObject
            {
                ["type"] = "auto",
                ["disable_parallel_tool_use"] = true
            },
            ["system"] = BuildCachedSystemBlocks(),
            ["tools"] = BuildCachedToolsArray(),
            ["messages"] = prunedMessages
        };

        string requestJson = payload.ToJsonString();

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint);
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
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

    public static JsonArray BuildCachedSystemBlocks() =>
        new()
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = SystemPromptText,
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
            }
        };

    public static JsonArray BuildCachedToolsArray()
    {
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
                "Fallback coordinate click at (x, y) in the current screenshot's coordinate space when the target is not in the UIA elements list. Protected by drift guard and Smart Zoom 1:1 crop verification on small/unindexed targets.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate in current screenshot model space."),
                    ["y"] = IntProp("Y coordinate in current screenshot model space."),
                    ["label"] = StringProp("Short description of the target control (2-5 words)."),
                    ["button"] = JsonNode.Parse(buttonSchema.ToJsonString())!,
                    ["modifiers"] = JsonNode.Parse(modifierSchema.ToJsonString())!
                },
                required: ["x", "y", "label"]),

            CreateTool(
                "zoom",
                "Inspect a 1:1 native physical-pixel crop centered around model (x, y) with outer margin coordinate rulers (no input injected). Use to pinpoint exact coordinates on dense or unindexed web/app UIs.",
                new JsonObject
                {
                    ["x"] = IntProp("Center X coordinate in current screenshot model space."),
                    ["y"] = IntProp("Center Y coordinate in current screenshot model space."),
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
                "Scroll the mouse wheel at (x, y) in current screenshot coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate to hover while scrolling."),
                    ["y"] = IntProp("Y coordinate to hover while scrolling."),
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
                "Click and drag with the left mouse button from (start_x, start_y) to (end_x, end_y) in current screenshot coordinates.",
                new JsonObject
                {
                    ["start_x"] = IntProp("Start X coordinate in screenshot space."),
                    ["start_y"] = IntProp("Start Y coordinate in screenshot space."),
                    ["end_x"] = IntProp("End X coordinate in screenshot space."),
                    ["end_y"] = IntProp("End Y coordinate in screenshot space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["start_x", "start_y", "end_x", "end_y"]),

            CreateTool(
                "draw_annotation",
                "Draw a click-through visual highlight ring or bounding box with a short label on the user's screen without injecting input.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate (top-left if width/height given, else target point)."),
                    ["y"] = IntProp("Y coordinate (top-left if width/height given, else target point)."),
                    ["width"] = IntProp("Optional bounding box width in screenshot space."),
                    ["height"] = IntProp("Optional bounding box height in screenshot space."),
                    ["label"] = StringProp("Short label displayed beside the annotation."),
                    ["duration_ms"] = IntProp("Display duration in milliseconds (default 1800).")
                },
                required: ["x", "y", "label"]),

            CreateTool(
                "run_powershell",
                "Run a local Windows PowerShell command for fast bulk file, shortcut, or system inspection/cleanup.",
                new JsonObject
                {
                    ["command"] = StringProp("PowerShell script/command to execute."),
                    ["reason"] = StringProp("Short explanation of what the command inspects or changes."),
                    ["timeout_seconds"] = IntProp("Optional timeout in seconds (5-45, default 15).")
                },
                required: ["command", "reason"]),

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
    /// Clones conversation history while pruning:
    /// 1) Full-screen base64 screenshots older than keepRecentScreenshots user turns
    /// 2) Zoom-crop images inside tool_result blocks on all turns except the latest user turn
    /// 3) Stale [UIA_SNAPSHOT #...] JSON dumps on all turns except the latest user turn (saving ~1,200 tokens/turn!)
    /// </summary>
    public static JsonArray BuildTokenPrunedMessagesArray(
        IReadOnlyList<JsonObject> history,
        int keepRecentScreenshots)
    {
        var userIndices = new List<int>();
        var userIndicesWithImages = new List<int>();

        for (int i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            if (msg["role"]?.GetValue<string>() == "user" && msg["content"] is JsonArray contentArr)
            {
                userIndices.Add(i);
                bool hasImage = contentArr.Any(n => n is JsonObject obj && obj["type"]?.GetValue<string>() == "image");
                if (hasImage)
                {
                    userIndicesWithImages.Add(i);
                }
            }
        }

        int latestUserIndex = userIndices.Count > 0 ? userIndices[^1] : -1;
        var keepImageSet = userIndicesWithImages
            .Skip(Math.Max(0, userIndicesWithImages.Count - keepRecentScreenshots))
            .ToHashSet();

        var output = new JsonArray();
        for (int i = 0; i < history.Count; i++)
        {
            var clone = JsonNode.Parse(history[i].ToJsonString())!.AsObject();
            if (clone["role"]?.GetValue<string>() == "user" && clone["content"] is JsonArray contentArr)
            {
                bool isLatestUserTurn = i == latestUserIndex;
                bool keepScreenshot = keepImageSet.Contains(i);

                for (int c = 0; c < contentArr.Count; c++)
                {
                    if (contentArr[c] is not JsonObject block)
                    {
                        continue;
                    }

                    string? bType = block["type"]?.GetValue<string>();

                    if (bType == "image" && !keepScreenshot)
                    {
                        contentArr[c] = new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "[Earlier screenshot omitted to conserve tokens]"
                        };
                    }
                    else if (bType == "text" && !isLatestUserTurn)
                    {
                        string? txt = block["text"]?.GetValue<string>();
                        if (txt is not null && txt.StartsWith(UiaSnapshotBlockPrefix, StringComparison.Ordinal))
                        {
                            contentArr[c] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "[Earlier UIA snapshot omitted — use current turn snapshotId]"
                            };
                        }
                    }
                    else if (bType == "tool_result" && !isLatestUserTurn && block["content"] is JsonArray trArr)
                    {
                        // Prune 1:1 zoom crop images embedded in older tool_results once consumed
                        for (int tc = 0; tc < trArr.Count; tc++)
                        {
                            if (trArr[tc] is JsonObject trItem && trItem["type"]?.GetValue<string>() == "image")
                            {
                                trArr[tc] = new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] = "[Earlier 1:1 zoom crop omitted]"
                                };
                            }
                        }
                    }
                }
            }

            output.Add(clone);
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

                // Omit prefix-bound 'thinking' / 'redacted_thinking' blocks from stored history so image/snapshot
                // pruning on earlier turns never invalidates cryptographic prefix signatures.
                if (type == "text")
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

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }
}
