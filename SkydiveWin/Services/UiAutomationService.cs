using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Automation;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public sealed class UiElementInfo
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("controlType")]
    public required string ControlType { get; init; }

    [JsonPropertyName("x")]
    public required int X { get; init; }

    [JsonPropertyName("y")]
    public required int Y { get; init; }

    [JsonPropertyName("width")]
    public required int Width { get; init; }

    [JsonPropertyName("height")]
    public required int Height { get; init; }
}

public sealed class ForegroundUiContext
{
    [JsonPropertyName("windowTitle")]
    public string WindowTitle { get; init; } = string.Empty;

    [JsonPropertyName("processName")]
    public string ProcessName { get; init; } = string.Empty;

    [JsonPropertyName("elements")]
    public List<UiElementInfo> Elements { get; init; } = new();

    public string ToCompactJson() =>
        JsonSerializer.Serialize(this, JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// Extracts a lightweight, pruned JSON snapshot of up to ~60 visible interactive UIA elements
/// from the currently foregrounded application window, scaled to the 1280x720 model coordinate space.
/// </summary>
public sealed class UiAutomationService : IUiAutomationService
{
    private const int MaxVisitedNodes = 750;
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMilliseconds(1600);

    private static readonly HashSet<int> InteractiveControlTypeIds = new()
    {
        ControlType.Button.Id,
        ControlType.Edit.Id,
        ControlType.Document.Id,
        ControlType.TabItem.Id,
        ControlType.MenuItem.Id,
        ControlType.ComboBox.Id,
        ControlType.CheckBox.Id,
        ControlType.RadioButton.Id,
        ControlType.Hyperlink.Id,
        ControlType.SplitButton.Id,
        ControlType.Slider.Id,
        ControlType.Spinner.Id,
        ControlType.ListItem.Id,
        ControlType.TreeItem.Id,
        ControlType.DataItem.Id
    };

    private readonly int _maxElements;

    public UiAutomationService(int maxElements = 60)
    {
        _maxElements = Math.Clamp(maxElements, 10, 120);
    }

    public async Task<ForegroundUiContext> ExtractForegroundContextAsync(
        ScreenScaleMap scaleMap,
        IntPtr preferredFallbackWindow,
        CancellationToken cancellationToken)
    {
        IntPtr targetHwnd = ResolveTargetWindow(preferredFallbackWindow);
        if (targetHwnd == IntPtr.Zero)
        {
            return new ForegroundUiContext();
        }

        var extractionTask = Task.Run(
            () => ExtractFromWindowHandle(targetHwnd, scaleMap, cancellationToken),
            cancellationToken);

        var completed = await Task.WhenAny(
            extractionTask,
            Task.Delay(ExtractionTimeout, cancellationToken));

        if (completed == extractionTask)
        {
            try
            {
                return await extractionTask;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return new ForegroundUiContext();
            }
        }

        return new ForegroundUiContext
        {
            WindowTitle = "(UI Automation timed out on busy window)"
        };
    }

    public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow)
    {
        uint selfPid = (uint)Environment.ProcessId;

        IntPtr fg = NativeMethods.GetForegroundWindow();

        // When the Windows Desktop (Progman / WorkerW) is foreground (e.g. after Win+D),
        // return the Desktop SysListView32 icon container directly instead of falling through
        // to hidden/occluded dialogs sitting behind the desktop in Z-order.
        if (IsDesktopWindow(fg))
        {
            IntPtr desktopList = FindDesktopListViewHandle();
            return desktopList != IntPtr.Zero ? desktopList : fg;
        }

        if (IsEligibleExternalWindow(fg, selfPid))
        {
            return fg;
        }

        // Walk Z-order from the foreground window downward to locate the top visible user app window.
        // Stop immediately if we hit the Desktop shell layer so we never inspect windows hidden behind Win+D.
        IntPtr cursor = fg;
        int guard = 0;
        while (cursor != IntPtr.Zero && guard++ < 150)
        {
            cursor = NativeMethods.GetWindow(cursor, NativeMethods.GW_HWNDNEXT);
            if (cursor == IntPtr.Zero)
            {
                break;
            }

            if (IsDesktopWindow(cursor))
            {
                IntPtr desktopList = FindDesktopListViewHandle();
                return desktopList != IntPtr.Zero ? desktopList : cursor;
            }

            if (IsEligibleExternalWindow(cursor, selfPid))
            {
                return cursor;
            }
        }

        if (IsEligibleExternalWindow(preferredFallbackWindow, selfPid))
        {
            return preferredFallbackWindow;
        }

        return IntPtr.Zero;
    }

    private static bool IsDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        string className = NativeMethods.GetWindowClassName(hwnd);
        if (className.Equals("Progman", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
        {
            // Only treat a WorkerW as the active desktop if it hosts SHELLDLL_DefView or is a full-screen desktop shell layer.
            if (NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                return true;
            }

            if (NativeMethods.GetWindowRect(hwnd, out var r) && r.Width >= 600 && r.Height >= 400)
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                try
                {
                    if (pid != 0)
                    {
                        using var proc = Process.GetProcessById((int)pid);
                        if (proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // Ignore process lookup failures.
                }
            }
        }

        return false;
    }

    private static IntPtr FindDesktopListViewHandle()
    {
        IntPtr progman = NativeMethods.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr listView = NativeMethods.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (listView != IntPtr.Zero)
                {
                    return listView;
                }
            }
        }

        IntPtr workerW = IntPtr.Zero;
        for (int i = 0; i < 64; i++)
        {
            workerW = NativeMethods.FindWindowEx(IntPtr.Zero, workerW, "WorkerW", null);
            if (workerW == IntPtr.Zero)
            {
                break;
            }

            IntPtr defView = NativeMethods.FindWindowEx(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr listView = NativeMethods.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (listView != IntPtr.Zero)
                {
                    return listView;
                }
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsEligibleExternalWindow(IntPtr hwnd, uint selfPid)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == selfPid)
        {
            return false;
        }

        long exStyle = NativeMethods.GetWindowLongPtrSafe(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        const long excludedExStyles = NativeMethods.WS_EX_TRANSPARENT
                                    | NativeMethods.WS_EX_TOOLWINDOW
                                    | NativeMethods.WS_EX_NOACTIVATE;
        if ((exStyle & excludedExStyles) != 0)
        {
            return false;
        }

        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
            && cloaked != 0)
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out var rect) || rect.Width < 40 || rect.Height < 40)
        {
            return false;
        }

        return true;
    }

    private ForegroundUiContext ExtractFromWindowHandle(
        IntPtr hwnd,
        ScreenScaleMap scaleMap,
        CancellationToken ct)
    {
        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return new ForegroundUiContext();
        }

        string windowTitle = SafeGetString(() => root.Current.Name);
        if (string.IsNullOrWhiteSpace(windowTitle)
            || windowTitle.Equals("FolderView", StringComparison.OrdinalIgnoreCase)
            || windowTitle.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
        {
            string cls = NativeMethods.GetWindowClassName(hwnd);
            if (cls.Equals("SysListView32", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("Progman", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
            {
                windowTitle = "Desktop";
            }
        }

        string processName = string.Empty;
        try
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                processName = proc.ProcessName;
            }
        }
        catch
        {
            // Process may have exited or restricted query rights.
        }

        var results = new List<UiElementInfo>(_maxElements);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<AutomationElement>();
        queue.Enqueue(root);

        var walker = TreeWalker.ControlViewWalker;
        var screenRect = new Rect(
            scaleMap.OriginX,
            scaleMap.OriginY,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight);

        int visited = 0;

        while (queue.Count > 0 && results.Count < _maxElements && visited < MaxVisitedNodes)
        {
            ct.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            visited++;

            if (current != root)
            {
                TryCollectInteractiveElement(current, scaleMap, screenRect, results, seenKeys);
                if (results.Count >= _maxElements)
                {
                    break;
                }
            }

            AutomationElement? child = null;
            try
            {
                child = walker.GetFirstChild(current);
            }
            catch
            {
                // Ignore transient UIA subtree errors.
            }

            int siblingsVisited = 0;
            while (child is not null && siblingsVisited++ < 120)
            {
                ct.ThrowIfCancellationRequested();
                queue.Enqueue(child);

                try
                {
                    child = walker.GetNextSibling(child);
                }
                catch
                {
                    break;
                }
            }
        }

        return new ForegroundUiContext
        {
            WindowTitle = SanitizeLabel(windowTitle, 90),
            ProcessName = processName,
            Elements = results
        };
    }

    private static void TryCollectInteractiveElement(
        AutomationElement element,
        ScreenScaleMap scaleMap,
        Rect screenRect,
        List<UiElementInfo> results,
        HashSet<string> seenKeys)
    {
        ControlType? controlType;
        Rect rect;
        bool isOffscreen;
        bool isEnabled;

        try
        {
            var current = element.Current;
            controlType = current.ControlType;
            isOffscreen = current.IsOffscreen;
            isEnabled = current.IsEnabled;
            rect = current.BoundingRectangle;
        }
        catch
        {
            return;
        }

        if (controlType is null || !InteractiveControlTypeIds.Contains(controlType.Id))
        {
            return;
        }

        if (isOffscreen || !isEnabled || rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height))
        {
            return;
        }

        if (rect.Width < 4 || rect.Height < 4 || !rect.IntersectsWith(screenRect))
        {
            return;
        }

        // Clamp physical rect to primary monitor bounds before projecting into 1280x720 space.
        Rect clipped = Rect.Intersect(rect, screenRect);
        if (clipped.IsEmpty || clipped.Width < 3 || clipped.Height < 3)
        {
            return;
        }

        string rawName = SafeGetString(() => element.Current.Name);
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = SafeGetString(() => element.Current.AutomationId);
        }

        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = SafeGetString(() => element.Current.HelpText);
        }

        string cleanName = SanitizeLabel(rawName, 72);
        string shortType = GetFriendlyControlTypeName(controlType);

        bool isInputField = controlType.Id == ControlType.Edit.Id
                         || controlType.Id == ControlType.Document.Id
                         || controlType.Id == ControlType.ComboBox.Id;

        if (string.IsNullOrEmpty(cleanName) && !isInputField)
        {
            return;
        }

        var (mx, my, mw, mh) = scaleMap.PhysicalRectToModel(
            clipped.Left,
            clipped.Top,
            clipped.Width,
            clipped.Height);

        string dedupKey = $"{shortType}|{cleanName}|{mx / 4}|{my / 4}";
        if (!seenKeys.Add(dedupKey))
        {
            return;
        }

        results.Add(new UiElementInfo
        {
            Name = cleanName,
            ControlType = shortType,
            X = mx,
            Y = my,
            Width = mw,
            Height = mh
        });
    }

    private static string GetFriendlyControlTypeName(ControlType ct)
    {
        string prog = ct.ProgrammaticName ?? "Control";
        int dot = prog.LastIndexOf('.');
        return dot >= 0 && dot + 1 < prog.Length ? prog[(dot + 1)..] : prog;
    }

    private static string SafeGetString(Func<string?> getter)
    {
        try
        {
            return getter() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string SanitizeLabel(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var span = value.AsSpan().Trim();
        var sb = new System.Text.StringBuilder(Math.Min(span.Length, maxLen));
        bool prevWhitespace = false;

        foreach (char c in span)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWhitespace)
                {
                    sb.Append(' ');
                    prevWhitespace = true;
                }
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
                prevWhitespace = false;
            }

            if (sb.Length >= maxLen)
            {
                break;
            }
        }

        return sb.ToString().Trim();
    }
}
