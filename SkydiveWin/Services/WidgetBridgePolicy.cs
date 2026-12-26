using System.Text;
using System.Text.Json.Nodes;
using SkydiveWin.Interop;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public enum WidgetBridgeActionKind
{
    Invalid,
    CopyText,
    PulseHighlight
}

public sealed record ParsedBridgeCommand(
    WidgetBridgeActionKind Kind,
    string? CopyText = null,
    bool RequiresMultilineConfirmation = false,
    string? ToastPreview = null,
    string? ConfirmPreview = null,
    int? ModelX = null,
    int? ModelY = null,
    int? ModelWidth = null,
    int? ModelHeight = null,
    string? Label = null,
    OverlayAccent Accent = OverlayAccent.Scroll,
    string? RejectionReason = null);

/// <summary>
/// Pure, unit-testable security policy, schema validator, rate limiter, clipboard sanitizer,
/// and anchor-rect geometry clamper for the narrow Phase 7 click-triggered widget <-> overlay bridge.
/// Direct keystroke insertion is intentionally excluded; only copyText and anchored pulseHighlight exist.
/// </summary>
public sealed class WidgetBridgePolicy
{
    public const int MaxRawMessageBytes = 24_576;
    public const int MaxCopyTextBytes = 16_384;
    public const int MaxToastPreviewChars = 60;
    public const int MaxActionsPerWindow = 5;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinActionCooldown = TimeSpan.FromMilliseconds(350);

    private readonly object _sync = new();
    private readonly Queue<DateTimeOffset> _recentActions = new();
    private DateTimeOffset _lastActionUtc = DateTimeOffset.MinValue;

    public bool TryConsumeRateLimit(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (nowUtc - _lastActionUtc < MinActionCooldown)
            {
                return false;
            }

            while (_recentActions.Count > 0 && nowUtc - _recentActions.Peek() > RateLimitWindow)
            {
                _recentActions.Dequeue();
            }

            if (_recentActions.Count >= MaxActionsPerWindow)
            {
                return false;
            }

            _recentActions.Enqueue(nowUtc);
            _lastActionUtc = nowUtc;
            return true;
        }
    }

    public static ParsedBridgeCommand ValidateAndParse(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Invalid("Empty bridge message.");
        }

        if (Encoding.UTF8.GetByteCount(rawJson) > MaxRawMessageBytes)
        {
            return Invalid("Bridge payload exceeds size limit.");
        }

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(rawJson)?.AsObject();
        }
        catch
        {
            return Invalid("Malformed bridge JSON.");
        }

        if (obj is null)
        {
            return Invalid("Bridge payload was not a JSON object.");
        }

        string action = (obj["action"]?.GetValue<string>() ?? string.Empty).Trim();
        return action switch
        {
            "copyText" => ParseCopyText(obj),
            "pulseHighlight" => ParsePulseHighlight(obj),
            _ => Invalid($"Unsupported bridge action '{action}'.")
        };
    }

    private static ParsedBridgeCommand ParseCopyText(JsonObject obj)
    {
        string? rawText;
        try
        {
            rawText = obj["text"]?.GetValue<string>();
        }
        catch
        {
            return Invalid("copyText requires a string 'text' field.");
        }

        if (string.IsNullOrEmpty(rawText))
        {
            return Invalid("copyText text was empty.");
        }

        // Strip trailing newlines so pasting into a terminal never auto-executes a command.
        string sanitized = rawText.TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return Invalid("copyText text contained only whitespace/newlines.");
        }

        if (Encoding.UTF8.GetByteCount(sanitized) > MaxCopyTextBytes)
        {
            return Invalid($"copyText exceeds {MaxCopyTextBytes:N0}-byte limit.");
        }

        bool isMultiline = sanitized.Contains('\n') || sanitized.Contains('\r');
        string preview = BuildCopyPreview(sanitized);
        string confirmPreview = BuildMultilineConfirmPreview(sanitized);

        return new ParsedBridgeCommand(
            WidgetBridgeActionKind.CopyText,
            CopyText: sanitized,
            RequiresMultilineConfirmation: isMultiline,
            ToastPreview: preview,
            ConfirmPreview: confirmPreview);
    }

    private static ParsedBridgeCommand ParsePulseHighlight(JsonObject obj)
    {
        if (!TryReadFiniteInt(obj["x"], out int mx) || !TryReadFiniteInt(obj["y"], out int my))
        {
            return Invalid("pulseHighlight requires numeric 'x' and 'y'.");
        }

        if (mx < 0 || mx > 4096 || my < 0 || my > 4096)
        {
            return Invalid("pulseHighlight coordinates out of range.");
        }

        int? mw = null;
        int? mh = null;
        if (obj["width"] is not null && obj["height"] is not null)
        {
            if (TryReadFiniteInt(obj["width"], out int w) && TryReadFiniteInt(obj["height"], out int h) && w >= 8 && h >= 8)
            {
                mw = Math.Clamp(w, 8, 1600);
                mh = Math.Clamp(h, 8, 1200);
            }
        }

        string? rawLabel = null;
        try
        {
            rawLabel = obj["label"]?.GetValue<string>();
        }
        catch
        {
            rawLabel = null;
        }

        // Use a dedicated violet bridge accent (distinct from native cyan click accent) so widget
        // highlights never visually spoof Navigator's own click previews.
        OverlayAccent accent = OverlayAccent.Scroll;

        return new ParsedBridgeCommand(
            WidgetBridgeActionKind.PulseHighlight,
            ModelX: mx,
            ModelY: my,
            ModelWidth: mw,
            ModelHeight: mh,
            Label: ArtifactHtmlSandbox.SanitizeTitle(string.IsNullOrWhiteSpace(rawLabel) ? "Highlight" : rawLabel),
            Accent: accent);
    }

    /// <summary>
    /// Clamps a widget-requested highlight strictly inside the anchored window's physical rectangle.
    /// Returns false if the requested region does not intersect the anchored window at all, preventing
    /// widgets from spoofing guidance over unrelated desktop windows.
    /// </summary>
    public static bool TryClampPhysicalRectToAnchor(
        int reqLeft,
        int reqTop,
        int reqWidth,
        int reqHeight,
        int anchorLeft,
        int anchorTop,
        int anchorRight,
        int anchorBottom,
        out int clampedLeft,
        out int clampedTop,
        out int clampedWidth,
        out int clampedHeight)
    {
        clampedLeft = 0;
        clampedTop = 0;
        clampedWidth = 0;
        clampedHeight = 0;

        if (anchorRight - anchorLeft < 16 || anchorBottom - anchorTop < 16)
        {
            return false;
        }

        int w = Math.Max(16, reqWidth);
        int h = Math.Max(16, reqHeight);
        int rLeft = reqLeft;
        int rTop = reqTop;
        int rRight = reqLeft + w;
        int rBottom = reqTop + h;

        int iLeft = Math.Max(rLeft, anchorLeft);
        int iTop = Math.Max(rTop, anchorTop);
        int iRight = Math.Min(rRight, anchorRight);
        int iBottom = Math.Min(rBottom, anchorBottom);

        if (iRight - iLeft < 8 || iBottom - iTop < 8)
        {
            return false;
        }

        clampedLeft = iLeft;
        clampedTop = iTop;
        clampedWidth = iRight - iLeft;
        clampedHeight = iBottom - iTop;
        return true;
    }

    /// <summary>
    /// Tags any widget-originated highlight with the widget's trusted title so it can never masquerade
    /// as native Navigator UI guidance (rejects "Navigator" as a widget spoof tag).
    /// </summary>
    public static string FormatTaggedHighlightLabel(string widgetTitle, string? requestedLabel)
    {
        string safeWidget = ArtifactHtmlSandbox.SanitizeTitle(widgetTitle);
        if (safeWidget.Equals("Navigator", StringComparison.OrdinalIgnoreCase)
            || safeWidget.StartsWith("Navigator ", StringComparison.OrdinalIgnoreCase)
            || safeWidget.StartsWith("Navigator·", StringComparison.OrdinalIgnoreCase))
        {
            safeWidget = "Widget";
        }
        if (safeWidget.Length > 24)
        {
            safeWidget = safeWidget[..21] + "...";
        }

        string safeLabel = ArtifactHtmlSandbox.SanitizeTitle(string.IsNullOrWhiteSpace(requestedLabel) ? "Highlight" : requestedLabel);
        string combined = $"[{safeWidget}] {safeLabel}";
        return combined.Length > 64 ? combined[..61] + "..." : combined;
    }

    public static string BuildMultilineConfirmPreview(string text, int maxLines = 6, int maxChars = 600)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        int shown = Math.Min(lines.Length, maxLines);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            foreach (char c in lines[i])
            {
                if (c == '\t')
                {
                    sb.Append("  ");
                }
                else if (char.IsControl(c))
                {
                    sb.Append($"\\x{(int)c:X2}");
                }
                else
                {
                    sb.Append(c);
                }

                if (sb.Length >= maxChars)
                {
                    break;
                }
            }

            if (sb.Length >= maxChars)
            {
                break;
            }
        }

        string result = sb.ToString();
        if (result.Length >= maxChars || lines.Length > maxLines)
        {
            result = result.TrimEnd() + $"\n... ({lines.Length} total lines, {Encoding.UTF8.GetByteCount(text):N0} bytes)";
        }

        return result;
    }

    public static string BuildCopyPreview(string text)
    {
        string singleLine = text.Replace("\r\n", " ↵ ").Replace('\n', '↵').Replace('\r', '↵').Trim();
        return singleLine.Length > MaxToastPreviewChars
            ? singleLine[..(MaxToastPreviewChars - 3)] + "..."
            : singleLine;
    }

    private static bool TryReadFiniteInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is null)
        {
            return false;
        }

        try
        {
            double d = node.GetValue<double>();
            if (!double.IsFinite(d))
            {
                return false;
            }
            value = (int)Math.Round(d);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ParsedBridgeCommand Invalid(string reason) =>
        new(WidgetBridgeActionKind.Invalid, RejectionReason: reason);
}
