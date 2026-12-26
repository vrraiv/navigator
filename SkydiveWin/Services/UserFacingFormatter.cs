using System.Text.RegularExpressions;

namespace SkydiveWin.Services;

/// <summary>
/// Translates internal errors, hotkeys, and agent events into calm, plain-English UI text
/// with zero exposed endpoints, HTTP codes, model IDs, or developer jargon.
/// Full diagnostic details remain in the disk log file.
/// </summary>
public static class UserFacingFormatter
{
    private static readonly Regex UrlRegex = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HttpStatusRegex = new(@"\bHTTP\s+(\d{3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string FormatHotkeyForDisplay(string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey))
        {
            return "Right Alt";
        }

        string trimmed = hotkey.Trim();
        return trimmed switch
        {
            "RightAlt" or "RAlt" or "RMenu" => "Right Alt",
            "LeftAlt" or "LAlt" or "LMenu" => "Left Alt",
            "RightCtrl" or "RCtrl" => "Right Ctrl",
            "LeftCtrl" or "LCtrl" => "Left Ctrl",
            "RightShift" or "RShift" => "Right Shift",
            "LeftShift" or "LShift" => "Left Shift",
            "CapsLock" => "Caps Lock",
            _ => trimmed
        };
    }

    public static string FormatError(Exception ex)
    {
        if (ex is DisplaySurfaceUnavailableException)
        {
            return "Screen is temporarily unavailable (locked or disconnected). Keep the desktop visible and try again.";
        }

        return SanitizeErrorMessage(ex.Message);
    }

    public static string SanitizeErrorMessage(string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return "Something went wrong. Please try again.";
        }

        string msg = rawMessage.Trim();

        // Parse explicit HTTP status codes first so 400 vs 401 vs 429 vs 5xx never misclassify or collide with timings like "1500ms".
        var httpMatch = HttpStatusRegex.Match(msg);
        if (httpMatch.Success && int.TryParse(httpMatch.Groups[1].Value, out int statusCode))
        {
            return statusCode switch
            {
                401 or 403 => "Your assistant key is missing or invalid. Check your configuration and try again.",
                429 => "The assistant is temporarily busy. Please wait a moment and try again.",
                529 or >= 500 => "The assistant service is temporarily unavailable. Please try again shortly.",
                >= 400 and < 500 => "The assistant couldn't process that request. Please try phrasing it differently.",
                _ => "Could not complete the request. Please try again."
            };
        }

        if (msg.Contains("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("authentication_error", StringComparison.OrdinalIgnoreCase))
        {
            return "Your assistant key is missing or invalid. Check your configuration and try again.";
        }

        if (msg.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase))
        {
            return "The assistant is temporarily busy. Please wait a moment and try again.";
        }

        if (msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return "The assistant service is temporarily unavailable. Please try again shortly.";
        }

        if (msg.Contains("UIPI", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("running as Administrator", StringComparison.OrdinalIgnoreCase))
        {
            return "This window requires administrator permissions. Restart Navigator as administrator to interact with it.";
        }

        if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("HttpClient", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not reach the assistant service. Check your internet connection and try again.";
        }

        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "The request took too long to respond. Please try again.";
        }

        if (msg.Contains("SendInput failed", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("CreateDIBSection", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("StretchBlt", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("BitBlt", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not interact with the current screen. Make sure the target window is visible and try again.";
        }

        // Strip any stray URLs or endpoints before returning a generic message.
        string stripped = UrlRegex.Replace(msg, string.Empty).Trim();
        if (stripped.Length > 180)
        {
            stripped = stripped[..177] + "...";
        }

        return string.IsNullOrWhiteSpace(stripped)
            ? "Something went wrong. Please try again."
            : stripped;
    }

    public static bool IsSensitiveInputLabel(string? labelOrRole)
    {
        if (string.IsNullOrWhiteSpace(labelOrRole))
        {
            return false;
        }

        string lower = labelOrRole.ToLowerInvariant();
        return lower.Contains("password", StringComparison.Ordinal)
            || lower.Contains("passcode", StringComparison.Ordinal)
            || lower.Contains("passphrase", StringComparison.Ordinal)
            || lower.Contains("pin", StringComparison.Ordinal)
            || lower.Contains("secret", StringComparison.Ordinal)
            || lower.Contains("api key", StringComparison.Ordinal);
    }

    public static string FormatFriendlyVoiceSetupNote(string rawVoiceLog)
    {
        if (string.IsNullOrWhiteSpace(rawVoiceLog))
        {
            return string.Empty;
        }

        if (rawVoiceLog.Contains("Downloading", StringComparison.OrdinalIgnoreCase))
        {
            return "Setting up voice recognition for the first time...";
        }

        if (rawVoiceLog.Contains("ready", StringComparison.OrdinalIgnoreCase)
            && rawVoiceLog.Contains("model", StringComparison.OrdinalIgnoreCase))
        {
            return "Voice recognition is ready.";
        }

        if (rawVoiceLog.Contains("too short", StringComparison.OrdinalIgnoreCase)
            || rawVoiceLog.Contains("quiet", StringComparison.OrdinalIgnoreCase))
        {
            return "Didn't catch that — hold the mic slightly longer and try again.";
        }

        return string.Empty;
    }
}
