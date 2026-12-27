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
                return WindowProbeInfo.None;
            }

            if (pid == 0)
            {
                return WindowProbeInfo.Unidentified(root);
            }

            string processName = string.Empty;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                processName = process.ProcessName;
            }
            catch
            {
                // The process exited or cannot be opened. The window class still identifies consoles.
            }

            string windowClass = NativeMethods.GetWindowClassName(root);
            return new WindowProbeInfo(
                root,
                processName,
                windowClass,
                NativeMethods.GetWindowTitle(root),
                IsElevated: NativeMethods.IsProcessElevated(pid) == true,
                HasRunDialogControl: windowClass == "#32770"
                    && NativeMethods.GetDlgItem(root, CommandSurfacePolicy.RunDialogComboBoxId) != IntPtr.Zero);
        }
        catch
        {
            // Fail towards asking: an unidentified window is treated as a command surface.
            return WindowProbeInfo.Unidentified(root);
        }
    }
}
