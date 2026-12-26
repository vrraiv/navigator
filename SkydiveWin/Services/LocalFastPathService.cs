using System.Text.RegularExpressions;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public enum LocalFastPathAction
{
    MediaPlayPause,
    MediaNextTrack,
    MediaPrevTrack,
    VolumeMute,
    VolumeUp,
    VolumeDown,
    ShowDesktop,
    LockScreen
}

public sealed record LocalFastPathMatch(
    LocalFastPathAction Action,
    string Description);

/// <summary>
/// Tier-0 deterministic exact-match local fast-path for short, unambiguous media and OS commands.
/// Executes in milliseconds with zero LLM tokens; never intercepts multi-step or compound commands.
/// </summary>
public sealed class LocalFastPathService
{
    private static readonly Regex PunctuationRegex = new(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly Dictionary<string, LocalFastPathMatch> ExactPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pause"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["play"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["play pause"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["pause music"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["play music"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["resume music"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["pause spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["play spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["resume spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["press play on spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["press pause on spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["press play in spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),
        ["press pause in spotify"] = new(LocalFastPathAction.MediaPlayPause, "Toggled media play/pause"),

        ["next track"] = new(LocalFastPathAction.MediaNextTrack, "Skipped to next track"),
        ["next song"] = new(LocalFastPathAction.MediaNextTrack, "Skipped to next track"),
        ["skip track"] = new(LocalFastPathAction.MediaNextTrack, "Skipped to next track"),
        ["skip song"] = new(LocalFastPathAction.MediaNextTrack, "Skipped to next track"),

        ["previous track"] = new(LocalFastPathAction.MediaPrevTrack, "Returned to previous track"),
        ["previous song"] = new(LocalFastPathAction.MediaPrevTrack, "Returned to previous track"),
        ["last song"] = new(LocalFastPathAction.MediaPrevTrack, "Returned to previous track"),

        ["mute"] = new(LocalFastPathAction.VolumeMute, "Toggled system audio mute"),
        ["unmute"] = new(LocalFastPathAction.VolumeMute, "Toggled system audio mute"),
        ["toggle mute"] = new(LocalFastPathAction.VolumeMute, "Toggled system audio mute"),

        ["volume up"] = new(LocalFastPathAction.VolumeUp, "Increased system volume"),
        ["turn up volume"] = new(LocalFastPathAction.VolumeUp, "Increased system volume"),
        ["turn up the volume"] = new(LocalFastPathAction.VolumeUp, "Increased system volume"),
        ["louder"] = new(LocalFastPathAction.VolumeUp, "Increased system volume"),

        ["volume down"] = new(LocalFastPathAction.VolumeDown, "Decreased system volume"),
        ["turn down volume"] = new(LocalFastPathAction.VolumeDown, "Decreased system volume"),
        ["turn down the volume"] = new(LocalFastPathAction.VolumeDown, "Decreased system volume"),
        ["quieter"] = new(LocalFastPathAction.VolumeDown, "Decreased system volume"),

        ["show desktop"] = new(LocalFastPathAction.ShowDesktop, "Toggled Windows desktop (Win+D)"),
        ["go to desktop"] = new(LocalFastPathAction.ShowDesktop, "Toggled Windows desktop (Win+D)"),
        ["go to the desktop"] = new(LocalFastPathAction.ShowDesktop, "Toggled Windows desktop (Win+D)"),

        ["lock screen"] = new(LocalFastPathAction.LockScreen, "Locked workstation"),
        ["lock computer"] = new(LocalFastPathAction.LockScreen, "Locked workstation"),
        ["lock pc"] = new(LocalFastPathAction.LockScreen, "Locked workstation")
    };

    public static LocalFastPathMatch? TryMatch(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction))
        {
            return null;
        }

        string cleaned = PunctuationRegex.Replace(instruction.Trim(), " ");
        cleaned = WhitespaceRegex.Replace(cleaned, " ").Trim();
        return ExactPhrases.TryGetValue(cleaned, out var match) ? match : null;
    }

    public async Task<string> ExecuteAsync(
        LocalFastPathMatch match,
        InputService inputService,
        bool dryRun,
        CancellationToken ct)
    {
        if (dryRun)
        {
            return $"[DRY RUN] Local fast-path matched ({match.Action}): {match.Description}.";
        }

        switch (match.Action)
        {
            case LocalFastPathAction.MediaPlayPause:
                await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_MEDIA_PLAY_PAUSE, extended: true, ct);
                break;
            case LocalFastPathAction.MediaNextTrack:
                await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_MEDIA_NEXT_TRACK, extended: true, ct);
                break;
            case LocalFastPathAction.MediaPrevTrack:
                await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_MEDIA_PREV_TRACK, extended: true, ct);
                break;
            case LocalFastPathAction.VolumeMute:
                await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_VOLUME_MUTE, extended: true, ct);
                break;
            case LocalFastPathAction.VolumeUp:
                for (int i = 0; i < 3; i++)
                {
                    await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_VOLUME_UP, extended: true, ct);
                    await Task.Delay(25, ct);
                }
                break;
            case LocalFastPathAction.VolumeDown:
                for (int i = 0; i < 3; i++)
                {
                    await inputService.TapRawVirtualKeyAsync(NativeMethods.VK_VOLUME_DOWN, extended: true, ct);
                    await Task.Delay(25, ct);
                }
                break;
            case LocalFastPathAction.ShowDesktop:
                await inputService.PressKeyAsync("Win+D", ct);
                break;
            case LocalFastPathAction.LockScreen:
                NativeMethods.LockWorkStation();
                break;
        }

        return $"[Fast Path · 0 tokens] {match.Description}.";
    }
}
