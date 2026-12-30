using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Tracks top-level anchored windows via Win32 SetWinEventHook (WINEVENT_OUTOFCONTEXT)
/// so persistent overlay annotations translate cleanly when the user moves an app window,
/// hide when minimized, and auto-dismiss if the window closes.
/// </summary>
public sealed class WindowAnchorTracker : IDisposable
{
    private sealed class TrackedWindow
    {
        public IntPtr Hwnd { get; }
        public NativeMethods.RECT InitialRect { get; }
        public HashSet<string> Owners { get; }

        public TrackedWindow(IntPtr hwnd, NativeMethods.RECT initialRect, string initialOwner)
        {
            Hwnd = hwnd;
            InitialRect = initialRect;
            Owners = new HashSet<string>(StringComparer.Ordinal) { initialOwner };
        }
    }

    private readonly NativeMethods.WinEventDelegate _eventCallback;
    private readonly Dictionary<IntPtr, TrackedWindow> _tracked = new();
    private IntPtr _locationHook;
    private IntPtr _minimizeHook;
    private IntPtr _lifecycleHook;
    private IntPtr _scrollValueHook;
    private IntPtr _foregroundHook;
    private bool _disposed;

    public event Action<IntPtr, int, int, bool>? WindowPositionChanged;
    public event Action<IntPtr>? WindowClosed;
    public event Action<IntPtr, int>? WindowScrollValueChanged;
    public event Action<IntPtr>? ForegroundWindowChanged;

    public WindowAnchorTracker()
    {
        // Keep rooted delegate reference for the lifetime of the WinEvent hooks.
        _eventCallback = OnWinEvent;
    }

    public bool HasTrackedWindows => _tracked.Count > 0;

    public bool TrackWindow(IntPtr hwnd, out int currentDeltaX, out int currentDeltaY, string ownerKey = "default")
    {
        currentDeltaX = 0;
        currentDeltaY = 0;

        if (_disposed || hwnd == IntPtr.Zero)
        {
            return false;
        }

        IntPtr root = NativeMethods.GetRootWindow(hwnd);
        if (root == IntPtr.Zero || !NativeMethods.IsWindow(root) || NativeMethods.IsIconic(root))
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(root, out var nowRect))
        {
            return false;
        }

        if (_tracked.TryGetValue(root, out var existing))
        {
            existing.Owners.Add(ownerKey);
            (currentDeltaX, currentDeltaY) = ComputeAnchorDelta(
                existing.InitialRect.Left,
                existing.InitialRect.Top,
                nowRect.Left,
                nowRect.Top);
        }
        else
        {
            _tracked[root] = new TrackedWindow(root, nowRect, ownerKey);
        }

        EnsureHooksInstalled();
        return true;
    }

    public void UntrackWindow(IntPtr hwnd, string ownerKey)
    {
        if (hwnd == IntPtr.Zero || !_tracked.TryGetValue(hwnd, out var entry))
        {
            return;
        }

        entry.Owners.Remove(ownerKey);
        if (entry.Owners.Count == 0)
        {
            _tracked.Remove(hwnd);
        }

        if (_tracked.Count == 0)
        {
            UninstallHooks();
        }
    }

    public void UntrackOwner(string ownerKey)
    {
        if (_tracked.Count == 0)
        {
            return;
        }

        List<IntPtr>? toRemove = null;
        foreach (var (hwnd, entry) in _tracked)
        {
            entry.Owners.Remove(ownerKey);
            if (entry.Owners.Count == 0)
            {
                toRemove ??= new List<IntPtr>();
                toRemove.Add(hwnd);
            }
        }

        if (toRemove is not null)
        {
            foreach (var hwnd in toRemove)
            {
                _tracked.Remove(hwnd);
            }
        }

        if (_tracked.Count == 0)
        {
            UninstallHooks();
        }
    }

    public void Clear()
    {
        _tracked.Clear();
        UninstallHooks();
    }

    public static (int DeltaX, int DeltaY) ComputeAnchorDelta(
        int initialLeft,
        int initialTop,
        int currentLeft,
        int currentTop) =>
        (currentLeft - initialLeft, currentTop - initialTop);

    /// <summary>
    /// Computes an individual pinned item's translation relative to the window's position when that
    /// item was pinned, so items added after an earlier window move never jump on subsequent nudges.
    /// </summary>
    public static (int ItemDeltaX, int ItemDeltaY) ComputeItemTranslation(
        int currentWindowDeltaX,
        int currentWindowDeltaY,
        int itemBaselineDeltaX,
        int itemBaselineDeltaY) =>
        (currentWindowDeltaX - itemBaselineDeltaX, currentWindowDeltaY - itemBaselineDeltaY);

    private void EnsureHooksInstalled()
    {
        if (_disposed)
        {
            return;
        }

        if (_locationHook == IntPtr.Zero)
        {
            _locationHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _eventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }

        if (_minimizeHook == IntPtr.Zero)
        {
            _minimizeHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero,
                _eventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }

        if (_lifecycleHook == IntPtr.Zero)
        {
            _lifecycleHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_DESTROY,
                NativeMethods.EVENT_OBJECT_HIDE,
                IntPtr.Zero,
                _eventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }

        if (_scrollValueHook == IntPtr.Zero)
        {
            _scrollValueHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_VALUECHANGE,
                NativeMethods.EVENT_OBJECT_VALUECHANGE,
                IntPtr.Zero,
                _eventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }

        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _eventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }
    }

    private void UninstallHooks()
    {
        if (_locationHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }

        if (_minimizeHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_minimizeHook);
            _minimizeHook = IntPtr.Zero;
        }

        if (_lifecycleHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_lifecycleHook);
            _lifecycleHook = IntPtr.Zero;
        }

        if (_scrollValueHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_scrollValueHook);
            _scrollValueHook = IntPtr.Zero;
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            if (_tracked.Count > 0)
            {
                IntPtr fgRoot = NativeMethods.GetRootWindow(hwnd);
                if (fgRoot != IntPtr.Zero)
                {
                    ForegroundWindowChanged?.Invoke(fgRoot);
                }
            }
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_VALUECHANGE
            && idObject is NativeMethods.OBJID_VSCROLL or NativeMethods.OBJID_HSCROLL)
        {
            IntPtr root = NativeMethods.GetRootWindow(hwnd);
            if (root != IntPtr.Zero && _tracked.ContainsKey(root))
            {
                WindowScrollValueChanged?.Invoke(root, idObject);
            }
            return;
        }

        if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF)
        {
            return;
        }

        if (!_tracked.TryGetValue(hwnd, out var tracked))
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_DESTROY || !NativeMethods.IsWindow(hwnd))
        {
            _tracked.Remove(hwnd);
            WindowClosed?.Invoke(hwnd);
            if (_tracked.Count == 0)
            {
                UninstallHooks();
            }
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_HIDE || eventType == NativeMethods.EVENT_SYSTEM_MINIMIZESTART)
        {
            WindowPositionChanged?.Invoke(hwnd, 0, 0, true);
            return;
        }

        bool isHidden = !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd);
        if (isHidden)
        {
            WindowPositionChanged?.Invoke(hwnd, 0, 0, true);
            return;
        }

        if (NativeMethods.GetWindowRect(hwnd, out var nowRect))
        {
            var (dx, dy) = ComputeAnchorDelta(tracked.InitialRect.Left, tracked.InitialRect.Top, nowRect.Left, nowRect.Top);
            WindowPositionChanged?.Invoke(hwnd, dx, dy, false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tracked.Clear();
        UninstallHooks();
    }
}
