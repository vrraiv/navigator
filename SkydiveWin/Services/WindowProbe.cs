using System.Diagnostics;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>Reads live facts about windows, so the command-surface guard checks the window that input will reach.</summary>
public interface IWindowProbe
{
    WindowProbeInfo GetForeground();
    WindowProbeInfo GetAtPoint(int physicalX, int physicalY);
}

public sealed class Win32WindowProbe : IWindowProbe
{
    public WindowProbeInfo GetForeground() => Describe(NativeMethods.GetForegroundWindow());

    public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) =>
        Describe(NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = physicalX, Y = physicalY }));

    private static WindowProbeInfo Describe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return WindowProbeInfo.None;
        }

        IntPtr root = hwnd;
        try
        {
            IntPtr ancestor = NativeMethods.GetRootWindow(hwnd);
            if (ancestor != IntPtr.Zero)
            {
                root = ancestor;
            }

            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (pid == (uint)Environment.ProcessId)
            {
                return WindowProbeInfo.Self(root, NativeMethods.GetWindowTitle(root));
            }

            if (pid == 0)
            {
                return WindowProbeInfo.Unidentified(root);
            }

            string? processName = null;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                processName = process.ProcessName;
            }
            catch
            {
                // The process exited or cannot be opened. FromFacts treats a missing name as unidentified.
            }

            string windowClass = NativeMethods.GetWindowClassName(root);
            return CommandSurfacePolicy.FromFacts(
                root,
                processName,
                windowClass,
                NativeMethods.GetWindowTitle(root),
                // null when Windows will not open the process or its token
                isElevated: NativeMethods.IsProcessElevated(pid),
                hasRunDialogControl: windowClass == "#32770"
                    && NativeMethods.GetDlgItem(root, CommandSurfacePolicy.RunDialogComboBoxId) != IntPtr.Zero);
        }
        catch
        {
            // Fail towards asking: an unidentified window is treated as a command surface.
            return WindowProbeInfo.Unidentified(root);
        }
    }
}
