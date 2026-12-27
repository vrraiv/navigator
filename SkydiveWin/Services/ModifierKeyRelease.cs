using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Waits for the user to let go of Ctrl, Shift, Alt and the Windows key. An approval given with Ctrl+Shift+Y arrives
/// while those keys are still held, and anything typed or clicked in that moment reaches the target app as a
/// shortcut: letters are swallowed and Enter becomes Ctrl+Shift+Enter.
/// </summary>
public static class ModifierKeyRelease
{
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The decision source used when the keys never came up. The approval is then treated as not given, because
    /// input sent with Ctrl and Shift held can do something else entirely: Enter in the Run box starts the command
    /// as administrator.
    /// </summary>
    public const string StillHeldSource = "Keys still held (default deny)";
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(15);

    /// <summary>
    /// Returns true once no modifier is held, or false if one is still held when <paramref name="maxWait"/> runs out.
    /// </summary>
    public static async Task<bool> WaitAsync(
        Func<bool> anyModifierHeld,
        CancellationToken ct,
        TimeSpan? maxWait = null,
        TimeSpan? pollInterval = null)
    {
        TimeSpan limit = maxWait ?? DefaultMaxWait;
        TimeSpan interval = pollInterval ?? DefaultPollInterval;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (anyModifierHeld())
        {
            if (waited.Elapsed >= limit)
            {
                return false;
            }

            await Task.Delay(interval, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Reads the keyboard itself, so keys that Navigator sent do not count.</summary>
    public static bool AnyModifierPhysicallyHeld()
    {
        // VK_SHIFT, VK_CONTROL, VK_MENU (Alt), VK_LWIN, VK_RWIN
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
        {
            if ((NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0)
            {
                return true;
            }
        }

        return false;
    }
}
