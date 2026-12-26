using System.Diagnostics;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public sealed record WindowFocusResult(
    bool Success,
    IntPtr Handle,
    string Title,
    string ProcessName,
    string Message);

/// <summary>
/// Reliably locates and focuses an external top-level application window by title or process name.
/// Uses direct SetForegroundWindow followed by minimize-then-restore (no synthetic Alt keystrokes
/// that leave apps in menu mode, and no AttachThreadInput queue leaks), always verifying with GetForegroundWindow.
/// </summary>
public sealed class WindowFocusService
{
    private sealed record CandidateWindow(IntPtr Handle, string Title, string ProcessName, int Score);

    public async Task<WindowFocusResult> FocusWindowAsync(
        string query,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new WindowFocusResult(false, IntPtr.Zero, string.Empty, string.Empty, "Window query was empty.");
        }

        string needle = query.Trim();
        var candidates = EnumerateCandidateWindows(needle);
        if (candidates.Count == 0)
        {
            return new WindowFocusResult(
                false,
                IntPtr.Zero,
                string.Empty,
                string.Empty,
                $"No visible or minimized window matched '{needle}'.");
        }

        var best = candidates.OrderByDescending(c => c.Score).First();
        IntPtr target = best.Handle;

        if (NativeMethods.IsIconic(target))
        {
            NativeMethods.ShowWindow(target, NativeMethods.SW_RESTORE);
            await Task.Delay(80, ct);
        }

        // Attempt 1: direct SetForegroundWindow
        NativeMethods.SetForegroundWindow(target);
        await Task.Delay(40, ct);
        if (NativeMethods.GetForegroundWindow() == target)
        {
            return new WindowFocusResult(true, target, best.Title, best.ProcessName,
                $"Focused '{best.Title}' ({best.ProcessName}).");
        }

        // Attempt 2: minimize-then-restore — Windows treats restoring a window as a legitimate
        // foreground transition without injecting Alt keystrokes or attaching foreign input queues.
        NativeMethods.ShowWindow(target, NativeMethods.SW_MINIMIZE);
        await Task.Delay(45, ct);
        NativeMethods.ShowWindow(target, NativeMethods.SW_RESTORE);
        await Task.Delay(70, ct);
        NativeMethods.SetForegroundWindow(target);
        await Task.Delay(45, ct);

        IntPtr actualFg = NativeMethods.GetForegroundWindow();
        if (actualFg == target)
        {
            return new WindowFocusResult(true, target, best.Title, best.ProcessName,
                $"Focused '{best.Title}' ({best.ProcessName}).");
        }

        string actualTitle = NativeMethods.GetWindowTitle(actualFg);
        return new WindowFocusResult(
            false,
            target,
            best.Title,
            best.ProcessName,
            $"Found '{best.Title}' ({best.ProcessName}) but Windows kept focus on '{actualTitle}'.");
    }

    private static List<CandidateWindow> EnumerateCandidateWindows(string needle)
    {
        uint selfPid = (uint)Environment.ProcessId;
        var results = new List<CandidateWindow>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == selfPid)
            {
                return true;
            }

            long exStyle = NativeMethods.GetWindowLongPtrSafe(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            const long excludedExStyles = NativeMethods.WS_EX_TRANSPARENT
                                        | NativeMethods.WS_EX_TOOLWINDOW
                                        | NativeMethods.WS_EX_NOACTIVATE;
            if ((exStyle & excludedExStyles) != 0)
            {
                return true;
            }

            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0)
            {
                return true;
            }

            string title = NativeMethods.GetWindowTitle(hwnd).Trim();
            string procName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                // Process may have exited.
            }

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(procName))
            {
                return true;
            }

            int score = ScoreWindowMatch(title, procName, needle);
            if (score > 0)
            {
                results.Add(new CandidateWindow(hwnd, title, procName, score));
            }

            return true;
        }, IntPtr.Zero);

        return results;
    }

    public static int ScoreWindowMatch(string title, string processName, string query)
    {
        string q = query.Trim();
        if (q.Length == 0)
        {
            return 0;
        }

        int score = 0;
        if (processName.Equals(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 100);
        }
        else if (title.Equals(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 95);
        }
        else if (processName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 80);
        }
        else if (title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 75);
        }
        else if (processName.Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 65);
        }
        else if (title.Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 60);
        }

        return score;
    }
}
