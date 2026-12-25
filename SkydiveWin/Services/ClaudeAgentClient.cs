using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkydiveWin.Models;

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
/// native desktop-agent tool definitions and ephemeral prompt caching.
/// </summary>
public sealed class ClaudeAgentClient : IDisposable
{
    private const string MessagesEndpoint = "https://api.anthropic.com/v1/messages";
    private const string AnthropicVersion = "2023-06-01";

    private static readonly string SystemPromptText = """
        You are Navigator, a native Windows desktop agent inspired by Skydive.
        You observe the user's primary display as a 1280x720 screenshot (origin (0,0) at top-left, x in [0..1280], y in [0..720]) alongside a pruned Windows UI Automation (UIA) JSON list of visible interactive elements from the active foreground window.

        Guidelines:
        1. All UIA element bounding boxes (x, y, width, height) are already scaled to the exact same 1280x720 coordinate space as the screenshot. When clicking an element, target its visual center (approximately x + width/2, y + height/2) verified against the screenshot.
        2. Prefer executing one clear action per turn so you can verify the visual outcome on the next screenshot. You may pass x and y directly to type_text to click-and-type into an input field in one step.
        3. Use standard Windows and browser keyboard shortcuts via press_key when faster and more reliable than pixel clicking (for example: 'Ctrl+L' to focus a browser address bar before type_text with press_enter=true, 'Ctrl+T' for a new tab, or 'Win' to search and launch an app).
        4. For multi-item GUI selection, use click with modifiers (e.g. modifiers: ["Shift"] for contiguous range selection or ["Ctrl"] to add items) or drag for box-selection instead of clicking and deleting items one by one.
        5. For bulk file, shortcut, folder, or system inspection/cleanup tasks (for example: finding duplicate or broken desktop shortcuts, checking .lnk/.url targets, organizing many files), prefer run_powershell over opening dozens of GUI dialogs one by one. When deleting user files or shortcuts via PowerShell, ALWAYS move them to the Windows Recycle Bin using `[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($path, 'OnlyErrorDialogs', 'SendToRecycleBin')` (after `Add-Type -AssemblyName Microsoft.VisualBasic`) rather than permanent `Remove-Item`, unless permanent deletion was explicitly requested.
        6. Always include a short, clear label (2-4 words) on click, double_click, right_click, drag, type_text, and draw_annotation calls so the transparent screen overlay shows the user what you are targeting.
        7. If a previous click or key press produced 0.0% pixel change and the expected UI did not open, reconsider coordinates, try a keyboard shortcut (press_key), or inspect the UIA elements carefully rather than repeating identical failing clicks.
        8. Use draw_annotation when asked to point out, highlight, or explain UI controls without clicking them.
        9. Call done with a concise summary as soon as the user's instruction is satisfied, or if an action requires sensitive user confirmation (passwords, payments, irreversible deletions) not explicitly authorized.
        """;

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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "ANTHROPIC_API_KEY is missing. Set the ANTHROPIC_API_KEY environment variable before starting.");
        }

        var prunedMessages = BuildTokenPrunedMessagesArray(conversationHistory, keepRecentImages: 2);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 8192,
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
        var tools = new JsonArray
        {
            CreateTool(
                "click",
                "Left-click at (x, y) in 1280x720 screen coordinates. Optionally holds modifier keys like Shift or Ctrl during the click for multi-selection.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate in 1280x720 screenshot space."),
                    ["y"] = IntProp("Y coordinate in 1280x720 screenshot space."),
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
                "Double left-click at (x, y) in 1280x720 screen coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate in 1280x720 screenshot space."),
                    ["y"] = IntProp("Y coordinate in 1280x720 screenshot space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["x", "y"]),

            CreateTool(
                "right_click",
                "Right-click (context menu) at (x, y) in 1280x720 screen coordinates.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate in 1280x720 screenshot space."),
                    ["y"] = IntProp("Y coordinate in 1280x720 screenshot space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["x", "y"]),

            CreateTool(
                "type_text",
                "Type Unicode text via keyboard input. Optionally clicks (x, y) first to focus the input control.",
                new JsonObject
                {
                    ["text"] = StringProp("Exact text string to type."),
                    ["x"] = IntProp("Optional X coordinate in 1280x720 space to click before typing."),
                    ["y"] = IntProp("Optional Y coordinate in 1280x720 space to click before typing."),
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
                "Scroll the mouse wheel at (x, y) in 1280x720 screen coordinates.",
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
                "Draw a click-through visual highlight ring or bounding box with a short label on the user's screen without injecting mouse or keyboard input.",
                new JsonObject
                {
                    ["x"] = IntProp("X coordinate (top-left if width/height given, else target point) in 1280x720 space."),
                    ["y"] = IntProp("Y coordinate (top-left if width/height given, else target point) in 1280x720 space."),
                    ["width"] = IntProp("Optional bounding box width in 1280x720 space."),
                    ["height"] = IntProp("Optional bounding box height in 1280x720 space."),
                    ["label"] = StringProp("Short label to display beside the annotation."),
                    ["duration_ms"] = IntProp("Display duration in milliseconds (default 1800).")
                },
                required: ["x", "y", "label"]),

            CreateTool(
                "drag",
                "Click and drag with the left mouse button from (start_x, start_y) to (end_x, end_y) in 1280x720 screen coordinates (useful for box-selecting icons, moving windows, or dragging sliders).",
                new JsonObject
                {
                    ["start_x"] = IntProp("Start X coordinate in 1280x720 space."),
                    ["start_y"] = IntProp("Start Y coordinate in 1280x720 space."),
                    ["end_x"] = IntProp("End X coordinate in 1280x720 space."),
                    ["end_y"] = IntProp("End Y coordinate in 1280x720 space."),
                    ["label"] = StringProp("Short label displayed on the click-through overlay.")
                },
                required: ["start_x", "start_y", "end_x", "end_y"]),

            CreateTool(
                "run_powershell",
                "Run a local Windows PowerShell command for fast bulk file, desktop shortcut, or system inspection and operations (e.g., auditing .lnk/.url shortcuts for duplicates or broken targets and moving them safely to the Recycle Bin). Returns exit code, stdout, and stderr.",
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
                cacheEphemeral: true) // Ephemeral cache breakpoint covering all tool definitions
        };

        return tools;
    }

    /// <summary>
    /// Clones conversation history while replacing older base64 screenshot blocks beyond the last
    /// keepRecentImages user turns so multi-turn sessions do not pay quadratic vision token costs.
    /// </summary>
    private static JsonArray BuildTokenPrunedMessagesArray(
        IReadOnlyList<JsonObject> history,
        int keepRecentImages)
    {
        var userIndicesWithImages = new List<int>();
        for (int i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            if (msg["role"]?.GetValue<string>() == "user" && msg["content"] is JsonArray contentArr)
            {
                bool hasImage = contentArr.Any(n => n is JsonObject obj && obj["type"]?.GetValue<string>() == "image");
                if (hasImage)
                {
                    userIndicesWithImages.Add(i);
                }
            }
        }

        var keepSet = userIndicesWithImages
            .Skip(Math.Max(0, userIndicesWithImages.Count - keepRecentImages))
            .ToHashSet();

        var output = new JsonArray();
        for (int i = 0; i < history.Count; i++)
        {
            var clone = JsonNode.Parse(history[i].ToJsonString())!.AsObject();
            if (clone["role"]?.GetValue<string>() == "user"
                && !keepSet.Contains(i)
                && clone["content"] is JsonArray contentArr)
            {
                for (int c = 0; c < contentArr.Count; c++)
                {
                    if (contentArr[c] is JsonObject block && block["type"]?.GetValue<string>() == "image")
                    {
                        contentArr[c] = new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "[Earlier screenshot omitted to conserve tokens]"
                        };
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

                // Omit prefix-bound 'thinking' / 'redacted_thinking' blocks from stored history:
                // pruning older screenshots on later turns changes the conversation prefix, which would
                // otherwise invalidate signed thinking blocks with HTTP 400.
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
