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
/// Client for the Anthropic Messages API (/v1/messages) supporting append-only history,
/// server-side context editing (context-management-2025-06-27), configurable effort,
/// ephemeral prompt caching, and aspect-preserving desktop-agent tool definitions.
/// </summary>
public sealed class ClaudeAgentClient : IDisposable
{
    private const string MessagesEndpoint = "https://api.anthropic.com/v1/messages";
    private const string AnthropicVersion = "2023-06-01";
    public const string ContextManagementBeta = "context-management-2025-06-27";

    private readonly HttpClient _httpClient;
    private readonly bool _disposeClient;

    public ClaudeAgentClient(HttpMessageHandler? customHandler = null)
    {
        if (customHandler is not null)
        {
            _httpClient = new HttpClient(customHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(90)
            };
            _disposeClient = true;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(90)
            };
            _disposeClient = true;
        }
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
            You are Navigator, a native Windows desktop agent inspired by Skydive.
            You observe the user's primary display as a {dims} screenshot (origin (0,0) at top-left, x in [0..{modelWidth}], y in [0..{modelHeight}]) alongside a pruned Windows UI Automation (UIA) JSON list of visible interactive elements from the active foreground window.

            Guidelines:
            1. All UIA element bounding boxes (x, y, width, height) are already scaled to the exact same {dims} coordinate space as the screenshot. When clicking an element, target its visual center (approximately x + width/2, y + height/2) verified against the screenshot.
            2. You may chain predictable consecutive actions in a single turn (for example: focus_window followed by press_key, or click followed by Shift+click and Delete) to minimize round trips. Pause to observe a new screenshot whenever the next coordinates depend on UI that has not opened yet.
            3. Use focus_window to bring an existing app window to the front instead of hunting on the taskbar, and use standard keyboard shortcuts via press_key when faster and more reliable than pixel clicking.
            4. For multi-item GUI selection, use click with modifiers (["Shift"] or ["Ctrl"]) or drag for box-selection instead of clicking items one by one.
            5. For bulk file, shortcut, folder, or system tasks, use the structured PowerShell/file tools instead of opening dozens of GUI dialogs:
               - Use query_powershell for read-only inspection (uses full PowerShell cmdlet names — no aliases, no .NET static/method calls; convenient variables $DesktopPath, $PublicDesktopPath, $DocumentsPath, $DownloadsPath and helpers Get-DesktopShortcuts / Get-ShortcutInfo are preloaded).
               - Use recycle_files to move unwanted files or shortcuts safely to the Windows Recycle Bin (always prefer this over run_powershell_mutate when deleting user files/shortcuts).
               - Use run_powershell_mutate ONLY for mutating scripts that cannot be done via recycle_files; it always prompts the user for explicit approval.
            6. If a tool result omits a screenshot because the screen did not change, rely on the fresh UIA snapshot or call screenshot if you explicitly need a fresh image.
            7. Always include a short, clear label (2-4 words) on click, double_click, right_click, drag, type_text, and draw_annotation calls so the transparent screen overlay shows the user what you are targeting.
            8. Use draw_annotation when asked to point out, highlight, or explain UI controls without clicking them.
            9. Call done with a concise summary as soon as the user's instruction is satisfied, or if an action requires sensitive user confirmation (passwords, payments, irreversible deletions) not explicitly authorized.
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

        return new JsonArray
        {
            CreateTool(
                "click",
                $"Left-click at (x, y) in {dims} screen coordinates. Optionally holds modifier keys like Shift or Ctrl during the click for multi-selection.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate in {dims} screenshot space."),
                    ["y"] = IntProp($"Y coordinate in {dims} screenshot space."),
                    ["modifiers"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("Shift", "Ctrl", "Alt")
                        },
                        ["description"] = "Optional modifier keys held during the click (e.g. ['Shift'] for range select, ['Ctrl'] for toggle select)."
                    },
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["x", "y"]),

            CreateTool(
                "double_click",
                $"Double left-click at (x, y) in {dims} screen coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate in {dims} screenshot space."),
                    ["y"] = IntProp($"Y coordinate in {dims} screenshot space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["x", "y"]),

            CreateTool(
                "right_click",
                $"Right-click (context menu) at (x, y) in {dims} screen coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate in {dims} screenshot space."),
                    ["y"] = IntProp($"Y coordinate in {dims} screenshot space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["x", "y"]),

            CreateTool(
                "drag",
                $"Click and drag with the left mouse button from (start_x, start_y) to (end_x, end_y) in {dims} screen coordinates.",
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
                "type_text",
                $"Type Unicode text via keyboard input. Optionally clicks (x, y) in {dims} space first to focus the input control.",
                new JsonObject
                {
                    ["text"] = StringProp("Exact text string to type."),
                    ["x"] = IntProp($"Optional X coordinate in {dims} space to click before typing."),
                    ["y"] = IntProp($"Optional Y coordinate in {dims} space to click before typing."),
                    ["press_enter"] = BoolProp("If true, presses Enter after typing."),
                    ["label"] = StringProp("Optional short label for the overlay highlight.")
                },
                required: ["text"]),

            CreateTool(
                "press_key",
                "Press a key or keyboard shortcut chord such as 'Enter', 'Tab', 'Escape', 'Ctrl+C', 'Ctrl+L', 'Ctrl+Shift+T', or 'Alt+F4'.",
                new JsonObject
                {
                    ["key"] = StringProp("Key name or '+'-separated key combo.")
                },
                required: ["key"]),

            CreateTool(
                "scroll",
                $"Scroll the mouse wheel at (x, y) in {dims} screen coordinates.",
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
                "draw_annotation",
                $"Draw a click-through visual highlight ring or bounding box with a short label on the user's screen in {dims} space without injecting mouse or keyboard input.",
                new JsonObject
                {
                    ["x"] = IntProp($"X coordinate (top-left if width/height given, else target point) in {dims} space."),
                    ["y"] = IntProp($"Y coordinate (top-left if width/height given, else target point) in {dims} space."),
                    ["width"] = IntProp($"Optional bounding box width in {dims} space."),
                    ["height"] = IntProp($"Optional bounding box height in {dims} space."),
                    ["label"] = StringProp("Short label to display beside the annotation."),
                    ["duration_ms"] = IntProp("Display duration in milliseconds (default 1800).")
                },
                required: ["x", "y", "label"]),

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
                cacheEphemeral: true) // Ephemeral cache breakpoint covering all tool definitions
        };
    }

    /// <summary>
    /// Clones conversation history strictly append-only (no rewriting of earlier turns) so Claude 5.x
    /// signed thinking blocks and prompt caches remain valid across turns; adds one moving ephemeral
    /// cache breakpoint on the last content block of the newest user message so the growing prefix caches.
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
