using System.Runtime.InteropServices;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Win32 SendInput wrapper for DPI-accurate physical mouse movement, left/double/right clicks,
/// Unicode text entry, key chords (e.g., Ctrl+C, Alt+F4, Ctrl+Shift+T), and mouse wheel scrolling.
/// </summary>
public sealed class InputService
{
    private static readonly int InputStructSize = Marshal.SizeOf<NativeMethods.INPUT>();

    private readonly bool _suppressed;
    private int _suppressedEventCount;
    private int _suppressedKeyDownCount;

    public static int NativeInputStructByteSize => InputStructSize;

    public InputService()
    {
    }

    private InputService(bool suppressed) => _suppressed = suppressed;

    /// <summary>
    /// Creates a service that sends nothing to Windows and only counts the events it would have sent. Tests use it so
    /// that a failing safety check can never type or click on the machine running them.
    /// </summary>
    public static InputService CreateSuppressed() => new(suppressed: true);

    /// <summary>Mouse and keyboard events withheld by a suppressed service. Always 0 on a real one.</summary>
    public int SuppressedEventCount => Volatile.Read(ref _suppressedEventCount);

    /// <summary>Key presses withheld by a suppressed service (key-down events only, so releasing modifiers is not counted).</summary>
    public int SuppressedKeyDownCount => Volatile.Read(ref _suppressedKeyDownCount);

    public void MoveMouse(int physicalX, int physicalY)
    {
        var (normX, normY) = ToNormalizedVirtualDesktopCoordinates(physicalX, physicalY);
        var input = CreateMouseInput(
            normX,
            normY,
            0,
            NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK);
        SendInputs(input);
    }

    public static (int PhysicalX, int PhysicalY) GetCurrentCursorPhysicalPosition()
    {
        return NativeMethods.GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    public async Task<(int StartX, int StartY)> GlideMouseAsync(
        int physicalX,
        int physicalY,
        int durationMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (startX, startY) = GetCurrentCursorPhysicalPosition();

        int dx = physicalX - startX;
        int dy = physicalY - startY;
        if (durationMs <= 0 || dx * dx + dy * dy < 24 * 24)
        {
            MoveMouse(physicalX, physicalY);
            return (startX, startY);
        }

        const int steps = 6;
        int stepDelay = Math.Max(8, Math.Clamp(durationMs, 40, 300) / steps);
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = i / (double)steps;
            double eased = 1.0 - Math.Pow(1.0 - t, 2.0); // ease-out quadratic
            int x = (int)Math.Round(startX + dx * eased);
            int y = (int)Math.Round(startY + dy * eased);
            MoveMouse(x, y);
            if (i < steps)
            {
                await Task.Delay(stepDelay, ct);
            }
        }

        return (startX, startY);
    }

    public async Task LeftClickAsync(
        int physicalX,
        int physicalY,
        CancellationToken ct,
        IReadOnlyList<string>? modifiers = null,
        int glideMs = 0)
    {
        ct.ThrowIfCancellationRequested();
        var pressedModifiers = new Stack<(ushort Vk, bool Extended)>();

        try
        {
            if (modifiers is { Count: > 0 })
            {
                foreach (string mod in modifiers)
                {
                    if (string.IsNullOrWhiteSpace(mod))
                    {
                        continue;
                    }

                    var (vk, extended, _) = ResolveVirtualKey(mod);
                    SendVirtualKey(vk, extended, keyUp: false);
                    pressedModifiers.Push((vk, extended));
                }

                if (pressedModifiers.Count > 0)
                {
                    await Task.Delay(20, ct);
                }
            }

            if (glideMs > 0)
            {
                await GlideMouseAsync(physicalX, physicalY, glideMs, ct);
            }
            else
            {
                MoveMouse(physicalX, physicalY);
            }
            await Task.Delay(20, ct);

            SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTDOWN));
            await Task.Delay(25, ct);
            SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTUP));

            if (pressedModifiers.Count > 0)
            {
                await Task.Delay(20, ct);
            }
        }
        finally
        {
            while (pressedModifiers.Count > 0)
            {
                var (vk, extended) = pressedModifiers.Pop();
                SendVirtualKey(vk, extended, keyUp: true);
            }
        }
    }

    public async Task DragAsync(
        int startPhysicalX,
        int startPhysicalY,
        int endPhysicalX,
        int endPhysicalY,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MoveMouse(startPhysicalX, startPhysicalY);
        await Task.Delay(25, ct);

        SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTDOWN));
        try
        {
            await Task.Delay(35, ct);

            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                double t = i / (double)steps;
                int x = (int)Math.Round(startPhysicalX + (endPhysicalX - startPhysicalX) * t);
                int y = (int)Math.Round(startPhysicalY + (endPhysicalY - startPhysicalY) * t);
                MoveMouse(x, y);
                await Task.Delay(15, ct);
            }

            await Task.Delay(30, ct);
        }
        finally
        {
            SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTUP));
        }
    }

    public async Task DoubleClickAsync(int physicalX, int physicalY, CancellationToken ct, int glideMs = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (glideMs > 0)
        {
            await GlideMouseAsync(physicalX, physicalY, glideMs, ct);
        }
        else
        {
            MoveMouse(physicalX, physicalY);
        }
        await Task.Delay(20, ct);

        SendInputs(
            CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTDOWN),
            CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTUP));

        await Task.Delay(55, ct);

        SendInputs(
            CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTDOWN),
            CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_LEFTUP));
    }

    public async Task RightClickAsync(int physicalX, int physicalY, CancellationToken ct, int glideMs = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (glideMs > 0)
        {
            await GlideMouseAsync(physicalX, physicalY, glideMs, ct);
        }
        else
        {
            MoveMouse(physicalX, physicalY);
        }
        await Task.Delay(20, ct);

        SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_RIGHTDOWN));
        await Task.Delay(25, ct);
        SendInputs(CreateMouseInput(0, 0, 0, NativeMethods.MOUSEEVENTF_RIGHTUP));
    }

    public async Task ScrollAsync(
        int physicalX,
        int physicalY,
        string direction,
        int notches,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MoveMouse(physicalX, physicalY);
        await Task.Delay(20, ct);

        int steps = Math.Clamp(notches <= 0 ? 3 : notches, 1, 25);
        string dir = (direction ?? "down").Trim().ToLowerInvariant();

        bool horizontal = dir is "left" or "right";
        uint flag = horizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL;
        int sign = dir switch
        {
            "up" => 1,
            "down" => -1,
            "right" => 1,
            "left" => -1,
            _ => -1
        };

        int delta = sign * steps * NativeMethods.WHEEL_DELTA;
        SendInputs(CreateMouseInput(0, 0, delta, flag));
    }

    public async Task ClearFocusedFieldAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await PressKeyAsync("Ctrl+A", ct);
        await Task.Delay(30, ct);
        await PressKeyAsync("Backspace", ct);
        await Task.Delay(25, ct);
    }

    public async Task<(int TypedChars, bool AbortedOnFocusLoss)> TypeTextChunkedAsync(
        string text,
        CancellationToken ct,
        Func<CancellationToken, Task<bool>>? verifyTargetStillActiveAsync = null,
        int chunkSize = 18)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (0, false);
        }

        int step = Math.Max(4, chunkSize);
        int typed = 0;

        for (int offset = 0; offset < text.Length; offset += step)
        {
            ct.ThrowIfCancellationRequested();
            if (offset > 0 && verifyTargetStillActiveAsync is not null)
            {
                bool stillValid = await verifyTargetStillActiveAsync(ct);
                if (!stillValid)
                {
                    return (typed, AbortedOnFocusLoss: true);
                }
            }

            int len = Math.Min(step, text.Length - offset);
            string slice = text.Substring(offset, len);
            await TypeTextAsync(slice, ct);
            typed += len;
        }

        return (typed, AbortedOnFocusLoss: false);
    }

    public void ReleaseCommonModifiers()
    {
        // Best-effort release of Ctrl, Shift, Alt in case an external popup interrupted a chord.
        ushort[] vks = [0x10, 0x11, 0x12];
        foreach (ushort vk in vks)
        {
            if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                try
                {
                    SendVirtualKey(vk, extended: false, keyUp: true);
                }
                catch
                {
                    // Ignore best-effort cleanup error.
                }
            }
        }
    }

    public async Task TypeTextAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            char ch = text[i];

            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    continue;
                }

                SendVirtualKeyTap(0x0D, extended: false); // VK_RETURN
            }
            else if (ch == '\n')
            {
                SendVirtualKeyTap(0x0D, extended: false); // VK_RETURN
            }
            else if (ch == '\t')
            {
                SendVirtualKeyTap(0x09, extended: false); // VK_TAB
            }
            else
            {
                var down = new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_KEYBOARD,
                    U = new NativeMethods.InputUnion
                    {
                        ki = new NativeMethods.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = ch,
                            dwFlags = NativeMethods.KEYEVENTF_UNICODE
                        }
                    }
                };

                var up = new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_KEYBOARD,
                    U = new NativeMethods.InputUnion
                    {
                        ki = new NativeMethods.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = ch,
                            dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP
                        }
                    }
                };

                SendInputs(down, up);
            }

            await Task.Delay(8, ct);
        }
    }

    public async Task TapRawVirtualKeyAsync(ushort vk, bool extended, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SendVirtualKey(vk, extended, keyUp: false);
        await Task.Delay(18, ct);
        SendVirtualKey(vk, extended, keyUp: true);
    }

    public async Task PressKeyAsync(string keyCombo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(keyCombo))
        {
            return;
        }

        var tokens = SplitKeyChord(keyCombo);
        if (tokens.Count == 0)
        {
            return;
        }

        var pressedModifiers = new Stack<(ushort Vk, bool Extended)>();

        try
        {
            var mainKeys = new List<(ushort Vk, bool Extended)>();

            foreach (string token in tokens)
            {
                var (vk, extended, isModifier) = ResolveVirtualKey(token);
                if (isModifier && tokens.Count > 1)
                {
                    SendVirtualKey(vk, extended, keyUp: false);
                    pressedModifiers.Push((vk, extended));
                }
                else
                {
                    mainKeys.Add((vk, extended));
                }
            }

            if (pressedModifiers.Count > 0)
            {
                await Task.Delay(15, ct);
            }

            foreach (var (vk, extended) in mainKeys)
            {
                ct.ThrowIfCancellationRequested();
                SendVirtualKey(vk, extended, keyUp: false);
                await Task.Delay(18, ct);
                SendVirtualKey(vk, extended, keyUp: true);
            }

            if (pressedModifiers.Count > 0)
            {
                await Task.Delay(12, ct);
            }
        }
        finally
        {
            // Always release held modifier keys even if cancelled mid-chord so OS modifiers never stick.
            while (pressedModifiers.Count > 0)
            {
                var (vk, extended) = pressedModifiers.Pop();
                SendVirtualKey(vk, extended, keyUp: true);
            }
        }
    }

    public static (int NormX, int NormY) ToNormalizedVirtualDesktopCoordinates(int physicalX, int physicalY)
    {
        int vLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        // Center-of-pixel mapping into [0..65535] that inverts cleanly in win32k without off-by-one drift.
        int normX = (int)Math.Clamp(((physicalX - vLeft) * 65536L + 32768L) / vWidth, 0L, 65535L);
        int normY = (int)Math.Clamp(((physicalY - vTop) * 65536L + 32768L) / vHeight, 0L, 65535L);
        return (normX, normY);
    }

    private static List<string> SplitKeyChord(string chord)
    {
        string trimmed = chord.Trim();
        if (trimmed == "+")
        {
            return new List<string> { "Plus" };
        }

        // Preserve trailing '+' as 'Plus' (e.g., "Ctrl++" -> ["Ctrl", "Plus"]).
        bool endsWithDoublePlus = trimmed.EndsWith("++", StringComparison.Ordinal);
        if (endsWithDoublePlus)
        {
            trimmed = trimmed[..^2] + "+Plus";
        }

        return trimmed
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static (ushort Vk, bool Extended, bool IsModifier) ResolveVirtualKey(string keyName)
    {
        string norm = keyName.Trim().ToLowerInvariant();

        switch (norm)
        {
            case "ctrl":
            case "control":
            case "lctrl":
            case "rctrl":
                return (0x11, false, true); // VK_CONTROL
            case "shift":
            case "lshift":
            case "rshift":
                return (0x10, false, true); // VK_SHIFT
            case "alt":
            case "menu":
            case "lalt":
            case "ralt":
                return (0x12, false, true); // VK_MENU
            case "win":
            case "windows":
            case "lwin":
            case "meta":
            case "super":
            case "cmd":
                return (0x5B, true, true); // VK_LWIN

            case "enter":
            case "return":
                return (0x0D, false, false);
            case "tab":
                return (0x09, false, false);
            case "esc":
            case "escape":
                return (0x1B, false, false);
            case "space":
            case "spacebar":
                return (0x20, false, false);
            case "backspace":
            case "back":
                return (0x08, false, false);
            case "delete":
            case "del":
                return (0x2E, true, false);
            case "insert":
            case "ins":
                return (0x2D, true, false);
            case "home":
                return (0x24, true, false);
            case "end":
                return (0x23, true, false);
            case "pageup":
            case "pgup":
            case "page_up":
                return (0x21, true, false);
            case "pagedown":
            case "pgdn":
            case "page_down":
                return (0x22, true, false);
            case "up":
            case "arrowup":
                return (0x26, true, false);
            case "down":
            case "arrowdown":
                return (0x28, true, false);
            case "left":
            case "arrowleft":
                return (0x25, true, false);
            case "right":
            case "arrowright":
                return (0x27, true, false);
            case "capslock":
                return (0x14, false, false);
            case "printscreen":
            case "prtsc":
                return (0x2C, true, false);
            case "apps":
            case "contextmenu":
                return (0x5D, true, false);

            case "plus":
            case "=":
            case "equals":
                return (0xBB, false, false); // VK_OEM_PLUS
            case "minus":
            case "-":
                return (0xBD, false, false); // VK_OEM_MINUS
            case "comma":
            case ",":
                return (0xBC, false, false); // VK_OEM_COMMA
            case "period":
            case "dot":
            case ".":
                return (0xBE, false, false); // VK_OEM_PERIOD
            case "slash":
            case "/":
                return (0xBF, false, false); // VK_OEM_2
            case "semicolon":
            case ";":
                return (0xBA, false, false); // VK_OEM_1
            case "quote":
            case "'":
                return (0xDE, false, false); // VK_OEM_7
            case "lbracket":
            case "[":
                return (0xDB, false, false); // VK_OEM_4
            case "rbracket":
            case "]":
                return (0xDD, false, false); // VK_OEM_6
            case "backslash":
            case "\\":
                return (0xDC, false, false); // VK_OEM_5
            case "backtick":
            case "grave":
            case "`":
                return (0xC0, false, false); // VK_OEM_3
        }

        // Function keys F1..F24
        if (norm.Length is >= 2 and <= 3 && norm[0] == 'f' && int.TryParse(norm[1..], out int fn) && fn is >= 1 and <= 24)
        {
            return ((ushort)(0x70 + fn - 1), false, false);
        }

        // Single ASCII letter or digit
        if (norm.Length == 1)
        {
            char c = char.ToUpperInvariant(norm[0]);
            if (c is >= 'A' and <= 'Z' || c is >= '0' and <= '9')
            {
                return (c, false, false);
            }
        }

        throw new ArgumentException($"Unsupported key token '{keyName}' in key combo.");
    }

    private void SendVirtualKeyTap(ushort vk, bool extended)
    {
        SendVirtualKey(vk, extended, keyUp: false);
        SendVirtualKey(vk, extended, keyUp: true);
    }

    private void SendVirtualKey(ushort vk, bool extended, bool keyUp)
    {
        uint flags = 0;
        if (extended)
        {
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        }

        if (keyUp)
        {
            flags |= NativeMethods.KEYEVENTF_KEYUP;
        }

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = flags
                }
            }
        };

        SendInputs(input);
    }

    private static NativeMethods.INPUT CreateMouseInput(int dx, int dy, int mouseData, uint flags) =>
        new()
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = mouseData,
                    dwFlags = flags
                }
            }
        };

    private void SendInputs(params NativeMethods.INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        if (_suppressed)
        {
            Interlocked.Add(ref _suppressedEventCount, inputs.Length);
            Interlocked.Add(
                ref _suppressedKeyDownCount,
                inputs.Count(i => i.type == NativeMethods.INPUT_KEYBOARD && (i.U.ki.dwFlags & NativeMethods.KEYEVENTF_KEYUP) == 0));
            return;
        }

        uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, InputStructSize);
        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"Win32 SendInput failed (error {err}, struct size {InputStructSize}).");
        }
    }
}
