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

        try
        {
            IntPtr root = NativeMethods.GetRootWindow(hwnd);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return WindowProbeInfo.None;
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
            return WindowProbeInfo.None;
        }
    }
}
