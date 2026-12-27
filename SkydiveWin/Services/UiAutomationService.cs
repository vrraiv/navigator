using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Automation;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public sealed class UiElementInfo
{
    [JsonPropertyName("id")]
    public required int Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("controlType")]
    public required string ControlType { get; init; }

    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    [JsonPropertyName("container")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Container { get; init; }

    [JsonPropertyName("focused")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Focused { get; init; }

    [JsonPropertyName("x")]
    public required int X { get; init; }

    [JsonPropertyName("y")]
    public required int Y { get; init; }

    [JsonPropertyName("width")]
    public required int Width { get; init; }

    [JsonPropertyName("height")]
    public required int Height { get; init; }
}

public sealed class FocusedUiSummary
{
    [JsonPropertyName("elementId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ElementId { get; init; }

    [JsonPropertyName("controlType")]
    public string ControlType { get; init; } = string.Empty;

    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("isEditable")]
    public bool IsEditable { get; init; }

    /// <summary>What UI Automation reports for the control, such as a web input of type "password".</summary>
    [JsonPropertyName("isPassword")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPassword { get; init; }

    public string FormatShort()
    {
        string rolePart = !string.IsNullOrWhiteSpace(Role) && !Role.Equals(ControlType, StringComparison.OrdinalIgnoreCase)
            ? $"{ControlType}/{Role}"
            : ControlType;
        string idPart = ElementId.HasValue ? $"#{ElementId.Value} " : string.Empty;
        string namePart = string.IsNullOrWhiteSpace(Name) ? "(unnamed)" : $"\"{Name}\"";
        return $"{idPart}{rolePart} {namePart} (editable={IsEditable})";
    }
}

public sealed class ForegroundUiContext
{
    [JsonPropertyName("snapshotId")]
    public int SnapshotId { get; init; }

    [JsonPropertyName("windowTitle")]
    public string WindowTitle { get; init; } = string.Empty;

    [JsonPropertyName("processName")]
    public string ProcessName { get; init; } = string.Empty;

    [JsonPropertyName("focused")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FocusedUiSummary? Focused { get; init; }

    [JsonPropertyName("elements")]
    public List<UiElementInfo> Elements { get; init; } = new();

    [JsonIgnore]
    public IntPtr TargetWindowHandle { get; init; }

    public string ToCompactJson() =>
        JsonSerializer.Serialize(this, JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record ResolvedLiveElement(
    bool Success,
    bool IsOccluded,
    int PhysicalClickX,
    int PhysicalClickY,
    Rect LivePhysicalBounds,
    string ElementLabel,
    string ControlType,
    bool IsEditable,
    IntPtr TargetWindowHwnd,
    string ErrorOrOcclusionReason,
    bool IsPassword = false);

public sealed record FocusVerificationResult(
    bool Verified,
    FocusedUiSummary? ActualFocus,
    string Reason);

public sealed record PointHitTestSummary(
    bool HitInteractiveControl,
    int? MatchedSnapshotElementId,
    string ControlType,
    string Name,
    Rect PhysicalBounds,
    bool IsCrowdedOrTiny);

/// <summary>
/// Dedicated-MTA Windows UI Automation service with lazy Chromium web-accessibility waking,
/// snapshot-versioned element IDs, seeded browser scopes (focused dialog -> reverse-sibling DOM portals -> FromPoint grid),
/// live click-time bounding-box re-query + occlusion check, and pre-type focus verification.
/// </summary>
public sealed class UiAutomationService : IUiAutomationService
{
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMilliseconds(1800);
    private static readonly TimeSpan LiveQueryTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly Guid IID_IAccessible = new("618736e0-3c3d-11cf-810c-00aa00389b71");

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

    private sealed class TrackedUiElement
    {
        public required int Id { get; init; }
        public required int SnapshotId { get; init; }
        public required AutomationElement Element { get; init; }
        public required int[]? RuntimeId { get; init; }
        public required string Name { get; init; }
        public required string ControlType { get; init; }
        public required string? Role { get; init; }
        public required string? Container { get; init; }
        public required bool IsEditable { get; init; }
        public required Rect SnapshotPhysicalBounds { get; init; }
        public required IntPtr TargetWindowHwnd { get; init; }
    }

    private readonly int _maxElements;
    private readonly object _snapshotLock = new();
    private readonly HashSet<IntPtr> _wokenRenderWidgets = new();

    private int _currentSnapshotId;
    private IntPtr _currentTargetWindow;
    private Dictionary<int, TrackedUiElement> _currentElements = new();

    public UiAutomationService(int maxElements = 75)
    {
        _maxElements = Math.Clamp(maxElements, 15, 140);
    }

    public int CurrentSnapshotId => Volatile.Read(ref _currentSnapshotId);

    public async Task<ForegroundUiContext> ExtractForegroundContextAsync(
        ScreenScaleMap scaleMap,
        IntPtr preferredFallbackWindow,
        CancellationToken cancellationToken)
    {
        int snapshotId = Interlocked.Increment(ref _currentSnapshotId);
        IntPtr targetHwnd = ResolveTargetWindow(preferredFallbackWindow);
        if (targetHwnd == IntPtr.Zero)
        {
            ClearSnapshotIfCurrent(snapshotId, IntPtr.Zero);
            return new ForegroundUiContext
            {
                SnapshotId = snapshotId
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ExtractionTimeout);

        return await RunOnMtaWithTimeoutAsync(
            () => ExtractFromWindowHandle(targetHwnd, snapshotId, scaleMap, timeoutCts.Token),
            ExtractionTimeout,
            fallbackFactory: () =>
            {
                try { timeoutCts.Cancel(); } catch { }
                ClearSnapshotIfCurrent(snapshotId, targetHwnd);
                return new ForegroundUiContext
                {
                    SnapshotId = snapshotId,
                    TargetWindowHandle = targetHwnd,
                    WindowTitle = "(UI Automation timed out on busy window)"
                };
            },
            cancellationToken);
    }

    private void ClearSnapshotIfCurrent(int snapshotId, IntPtr targetHwnd)
    {
        lock (_snapshotLock)
        {
            if (_currentSnapshotId == snapshotId)
            {
                _currentTargetWindow = targetHwnd;
                _currentElements = new Dictionary<int, TrackedUiElement>();
            }
        }
    }

    /// <summary>
    /// Resolves an element ID from the active snapshot to its LIVE click-time physical coordinates
    /// and verifies via AutomationElement.FromPoint that no popup/dropdown is occluding its center.
    /// </summary>
    public async Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(
        int snapshotId,
        int elementId,
        ScreenScaleMap scaleMap,
        CancellationToken ct)
    {
        int activeSnap = CurrentSnapshotId;
        if (snapshotId != activeSnap)
        {
            return new ResolvedLiveElement(
                Success: false,
                IsOccluded: false,
                0, 0, Rect.Empty,
                string.Empty, string.Empty, false, IntPtr.Zero,
                $"Stale snapshot_id {snapshotId} (current snapshot is #{activeSnap}). Re-read the latest UIA snapshot and use its updated element_id.");
        }

        TrackedUiElement? tracked;
        lock (_snapshotLock)
        {
            _currentElements.TryGetValue(elementId, out tracked);
        }

        if (tracked is null || tracked.SnapshotId != snapshotId)
        {
            return new ResolvedLiveElement(
                Success: false,
                IsOccluded: false,
                0, 0, Rect.Empty,
                string.Empty, string.Empty, false, IntPtr.Zero,
                $"Element #{elementId} was not found in snapshot #{activeSnap}.");
        }

        return await RunOnMtaWithTimeoutAsync(
            () => ResolveLiveElementOnMta(tracked, scaleMap),
            LiveQueryTimeout,
            fallbackFactory: () => new ResolvedLiveElement(
                Success: false,
                IsOccluded: false,
                0, 0, Rect.Empty,
                tracked.Name, tracked.ControlType, tracked.IsEditable, tracked.TargetWindowHwnd,
                $"Timed out querying live bounds for element #{elementId} (\"{tracked.Name}\")."),
            ct);
    }

    /// <summary>
    /// Polls UIA FocusedElement for up to maxPollMs after clicking an input to verify focus actually
    /// landed on the target (or its descendant / aria-activedescendant combobox option) before typing.
    /// </summary>
    public async Task<FocusVerificationResult> VerifyFocusAfterClickAsync(
        int snapshotId,
        int elementId,
        Rect clickedLivePhysicalBounds,
        int maxPollMs,
        CancellationToken ct)
    {
        TrackedUiElement? tracked;
        lock (_snapshotLock)
        {
            _currentElements.TryGetValue(elementId, out tracked);
        }

        if (tracked is null || tracked.SnapshotId != snapshotId)
        {
            return new FocusVerificationResult(false, null, "Element snapshot expired before focus check.");
        }

        int deadlineMs = Math.Clamp(maxPollMs, 120, 1000);
        var sw = Stopwatch.StartNew();
        FocusVerificationResult lastResult = new(false, null, "Focus did not settle on target.");

        while (sw.ElapsedMilliseconds < deadlineMs)
        {
            ct.ThrowIfCancellationRequested();

            lastResult = await RunOnMtaWithTimeoutAsync(
                () => CheckFocusMatchesTargetOnMta(tracked, clickedLivePhysicalBounds),
                TimeSpan.FromMilliseconds(300),
                fallbackFactory: () => new FocusVerificationResult(false, null, "Focus query timed out."),
                ct);

            if (lastResult.Verified)
            {
                return lastResult;
            }

            await Task.Delay(65, ct);
        }

        return lastResult;
    }

    public async Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct)
    {
        return await RunOnMtaWithTimeoutAsync(
            QueryLiveFocusOnMta,
            TimeSpan.FromMilliseconds(400),
            fallbackFactory: static () => null,
            ct);
    }

    public async Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct)
    {
        TrackedUiElement? tracked;
        lock (_snapshotLock)
        {
            _currentElements.TryGetValue(elementId, out tracked);
        }

        if (tracked is null || tracked.SnapshotId != snapshotId)
        {
            return null;
        }

        return await RunOnMtaWithTimeoutAsync(
            () => TryReadValueOnMta(tracked.Element),
            TimeSpan.FromMilliseconds(350),
            fallbackFactory: static () => null,
            ct);
    }

    /// <summary>
    /// Inspects what UIA sees at physical point (physicalX, physicalY) to check whether a raw click_point
    /// call lands cleanly on a known interactive control or needs Smart Zoom 1:1 confirmation.
    /// </summary>
    public async Task<PointHitTestSummary> HitTestPhysicalPointAsync(
        int physicalX,
        int physicalY,
        CancellationToken ct)
    {
        return await RunOnMtaWithTimeoutAsync(
            () => HitTestPhysicalPointOnMta(physicalX, physicalY),
            TimeSpan.FromMilliseconds(450),
            fallbackFactory: static () => new PointHitTestSummary(false, null, string.Empty, string.Empty, Rect.Empty, IsCrowdedOrTiny: true),
            ct);
    }

    public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow)
    {
        uint selfPid = (uint)Environment.ProcessId;
        IntPtr fg = NativeMethods.GetForegroundWindow();

        if (IsDesktopWindow(fg))
        {
            IntPtr desktopList = FindDesktopListViewHandle();
            return desktopList != IntPtr.Zero ? desktopList : fg;
        }

        if (IsEligibleExternalWindow(fg, selfPid))
        {
            return fg;
        }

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

    private ForegroundUiContext ExtractFromWindowHandle(
        IntPtr hwnd,
        int snapshotId,
        ScreenScaleMap scaleMap,
        CancellationToken ct)
    {
        // Wake Chromium's lazy web accessibility tree BEFORE starting the per-turn traversal stopwatch
        // so a one-time 650ms initial wake never starves Scope 1/2/3 deadlines.
        bool isChromium = IsChromiumTopWindow(hwnd);
        if (isChromium)
        {
            WakeChromiumRenderWidgets(hwnd, ct);
        }

        var sw = Stopwatch.StartNew();

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return new ForegroundUiContext { SnapshotId = snapshotId, TargetWindowHandle = hwnd };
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
        uint targetPid = 0;
        try
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out targetPid);
            if (targetPid != 0)
            {
                using var proc = Process.GetProcessById((int)targetPid);
                processName = proc.ProcessName;
            }
        }
        catch
        {
            // Ignore restricted process lookup.
        }

        var screenRect = new Rect(
            scaleMap.OriginX,
            scaleMap.OriginY,
            scaleMap.PhysicalWidth,
            scaleMap.PhysicalHeight);

        Rect windowRect = screenRect;
        if (NativeMethods.GetWindowRect(hwnd, out var nativeWinRect) && nativeWinRect.Width > 0 && nativeWinRect.Height > 0)
        {
            var wr = new Rect(nativeWinRect.Left, nativeWinRect.Top, nativeWinRect.Width, nativeWinRect.Height);
            Rect intersected = Rect.Intersect(wr, screenRect);
            if (!intersected.IsEmpty)
            {
                windowRect = intersected;
            }
        }

        var walker = TreeWalker.ControlViewWalker;
        var results = new List<UiElementInfo>(_maxElements);
        var trackedMap = new Dictionary<int, TrackedUiElement>(_maxElements);
        var seenRuntimeIds = new HashSet<string>(StringComparer.Ordinal);
        var seenSpatialKeys = new HashSet<string>(StringComparer.Ordinal);

        AutomationElement? focusedEl = TryGetExternalFocusedElement(targetPid);
        int[]? focusedRuntimeId = TryGetRuntimeId(focusedEl);
        int? focusedMatchedId = null;

        void CollectCandidate(AutomationElement candidate, string? containerLabel)
        {
            if (results.Count >= _maxElements)
            {
                return;
            }

            if (TryBuildElementEntry(
                    candidate,
                    snapshotId,
                    hwnd,
                    scaleMap,
                    windowRect,
                    containerLabel,
                    focusedRuntimeId,
                    results.Count + 1,
                    seenRuntimeIds,
                    seenSpatialKeys,
                    out UiElementInfo? info,
                    out TrackedUiElement? tracked))
            {
                results.Add(info!);
                trackedMap[info!.Id] = tracked!;
                if (info.Focused)
                {
                    focusedMatchedId = info.Id;
                }
            }
        }

        // === SEEDED SCOPE 1: Focused element + enclosing modal/dialog/listbox/menu container ===
        if (focusedEl is not null)
        {
            var (modalAncestor, modalLabel) = FindEnclosingPopupOrDialog(focusedEl, root, walker);
            if (modalAncestor is not null)
            {
                WalkSubtreeBounded(
                    modalAncestor,
                    walker,
                    reverseChildren: false,
                    maxNodes: 260,
                    deadlineMs: 380,
                    sw,
                    modalLabel,
                    CollectCandidate,
                    ct);
            }
            else
            {
                CollectCandidate(focusedEl, containerLabel: null);
                AutomationElement? focusParent = SafeWalk(() => walker.GetParent(focusedEl));
                if (focusParent is not null && !AreSameElement(focusParent, root))
                {
                    WalkImmediateChildren(focusParent, walker, reverse: false, maxChildren: 35, null, CollectCandidate, ct);
                }
            }
        }

        // === SEEDED SCOPE 2: Browser Document reverse-sibling walk (portals/modals like Gmail Compose sit at end of <body>) ===
        if (isChromium)
        {
            // Collect a small cap (<=10) of top browser-chrome controls (Omnibox address bar, Back, Reload, active tab)
            // so dozens of open tabs never starve web-page modals and inputs.
            int chromeBudgetBefore = results.Count;
            WalkBrowserToolbarCompact(root, walker, maxToolbarItems: 10, CollectCandidate, ct);
            _ = chromeBudgetBefore;

            AutomationElement? webDoc = FindChromiumDocumentElement(hwnd, root);
            if (webDoc is not null && results.Count < _maxElements && sw.ElapsedMilliseconds < 950)
            {
                // Walk Document children in REVERSE order first so tail portals (Compose dialog, autocomplete popups, toasts)
                // are indexed ahead of 500 inbox rows.
                WalkDocumentReversePortalsFirst(webDoc, walker, maxNodes: 650, deadlineMs: 950, sw, CollectCandidate, ct);
            }
        }
        else
        {
            // Native Win32 / WPF / Explorer window: walk reverse top-level dialogs first, then normal BFS
            WalkSubtreeBounded(
                root,
                walker,
                reverseChildren: true,
                maxNodes: 650,
                deadlineMs: 950,
                sw,
                containerLabel: null,
                CollectCandidate,
                ct);
        }

        // === SEEDED SCOPE 3: Coarse O(1) FromPoint hit-test grid across visible window (catches topmost non-occluded controls) ===
        if (results.Count < _maxElements && sw.ElapsedMilliseconds < 1250 && windowRect.Width >= 120 && windowRect.Height >= 120)
        {
            const int cols = 7;
            const int rows = 5;
            for (int gy = 1; gy <= rows && results.Count < _maxElements; gy++)
            {
                for (int gx = 1; gx <= cols && results.Count < _maxElements; gx++)
                {
                    if (sw.ElapsedMilliseconds >= 1300)
                    {
                        break;
                    }

                    ct.ThrowIfCancellationRequested();
                    double px = windowRect.Left + (windowRect.Width * gx) / (cols + 1.0);
                    double py = windowRect.Top + (windowRect.Height * gy) / (rows + 1.0);

                    AutomationElement? hit = SafeFromPoint(px, py);
                    if (hit is null)
                    {
                        continue;
                    }

                    AutomationElement? interactive = AscendToInteractiveElement(hit, walker, maxClimb: 4);
                    if (interactive is not null && BelongsToTargetProcess(interactive, targetPid))
                    {
                        var (_, popupName) = FindEnclosingPopupOrDialog(interactive, root, walker);
                        CollectCandidate(interactive, popupName);
                    }
                }
            }
        }

        FocusedUiSummary? focusSummary = BuildFocusedSummary(focusedEl, focusedMatchedId);

        lock (_snapshotLock)
        {
            // Guard against a cancelled/late worker overwriting a newer snapshot generation.
            if (_currentSnapshotId == snapshotId && !ct.IsCancellationRequested)
            {
                _currentTargetWindow = hwnd;
                _currentElements = trackedMap;
            }
        }

        return new ForegroundUiContext
        {
            SnapshotId = snapshotId,
            TargetWindowHandle = hwnd,
            WindowTitle = SanitizeLabel(windowTitle, 90),
            ProcessName = processName,
            Focused = focusSummary,
            Elements = results
        };
    }

    private ResolvedLiveElement ResolveLiveElementOnMta(TrackedUiElement tracked, ScreenScaleMap scaleMap)
    {
        IntPtr rootTargetHwnd = NativeMethods.GetRootWindow(tracked.TargetWindowHwnd);
        IntPtr currentFgRoot = NativeMethods.GetRootWindow(NativeMethods.GetForegroundWindow());

        if (rootTargetHwnd != IntPtr.Zero
            && currentFgRoot != IntPtr.Zero
            && currentFgRoot != rootTargetHwnd
            && !IsDesktopWindow(tracked.TargetWindowHwnd))
        {
            uint fgPid = 0;
            NativeMethods.GetWindowThreadProcessId(currentFgRoot, out fgPid);
            if (fgPid != (uint)Environment.ProcessId)
            {
                string fgClass = NativeMethods.GetWindowClassName(currentFgRoot);
                return new ResolvedLiveElement(
                    Success: false,
                    IsOccluded: true,
                    0, 0, Rect.Empty,
                    tracked.Name, tracked.ControlType, tracked.IsEditable, tracked.TargetWindowHwnd,
                    $"Foreground window changed (now '{fgClass}', 0x{currentFgRoot:X}) since snapshot #{tracked.SnapshotId} was captured.");
            }
        }

        AutomationElement liveEl = tracked.Element;
        Rect liveRect = TryGetValidPhysicalRect(liveEl);

        if (liveRect.IsEmpty)
        {
            // Attempt strict unique fingerprint re-resolution if DOM node re-rendered in place
            AutomationElement? reResolved = TryReResolveByFingerprint(tracked);
            if (reResolved is not null)
            {
                liveEl = reResolved;
                liveRect = TryGetValidPhysicalRect(liveEl);
            }
        }

        if (liveRect.IsEmpty)
        {
            return new ResolvedLiveElement(
                Success: false,
                IsOccluded: false,
                0, 0, Rect.Empty,
                tracked.Name, tracked.ControlType, tracked.IsEditable, tracked.TargetWindowHwnd,
                $"Element #{tracked.Id} (\"{tracked.Name}\") is no longer visible or was unmounted since snapshot #{tracked.SnapshotId}.");
        }

        var screenRect = new Rect(scaleMap.OriginX, scaleMap.OriginY, scaleMap.PhysicalWidth, scaleMap.PhysicalHeight);
        Rect clipped = Rect.Intersect(liveRect, screenRect);
        if (NativeMethods.GetWindowRect(tracked.TargetWindowHwnd, out var winR) && winR.Width > 0 && winR.Height > 0)
        {
            clipped = Rect.Intersect(clipped, new Rect(winR.Left, winR.Top, winR.Width, winR.Height));
        }

        if (clipped.IsEmpty || clipped.Width < 3 || clipped.Height < 3)
        {
            return new ResolvedLiveElement(
                Success: false,
                IsOccluded: false,
                0, 0, Rect.Empty,
                tracked.Name, tracked.ControlType, tracked.IsEditable, tracked.TargetWindowHwnd,
                $"Element #{tracked.Id} (\"{tracked.Name}\") moved offscreen.");
        }

        // For wide multi-line editors/documents, click comfortably inside upper-left text area rather than dead-center
        // where embedded images/links might sit; for standard inputs/buttons, click center.
        int clickPx = (int)Math.Round(clipped.Left + clipped.Width * 0.5);
        int clickPy = (int)Math.Round(clipped.Top + clipped.Height * 0.5);
        if (tracked.ControlType.Equals("Document", StringComparison.OrdinalIgnoreCase) && clipped.Height > 140)
        {
            clickPx = (int)Math.Round(clipped.Left + Math.Min(80, clipped.Width * 0.35));
            clickPy = (int)Math.Round(clipped.Top + Math.Min(48, clipped.Height * 0.25));
        }

        // Live FromPoint occlusion check: verify no newly-opened popup/autocomplete dropdown is covering (clickPx, clickPy)
        AutomationElement? hit = SafeFromPoint(clickPx, clickPy);
        if (hit is not null && !IsHitCompatibleWithTarget(hit, liveEl, clipped, tracked))
        {
            string hitName = SanitizeLabel(SafeGetString(() => hit.Current.Name), 48);
            string hitRole = SanitizeLabel(SafeGetString(() => hit.Current.LocalizedControlType), 28);
            string occluder = string.IsNullOrWhiteSpace(hitName) ? hitRole : $"{hitRole} \"{hitName}\"";

            return new ResolvedLiveElement(
                Success: false,
                IsOccluded: true,
                clickPx,
                clickPy,
                clipped,
                tracked.Name,
                tracked.ControlType,
                tracked.IsEditable,
                tracked.TargetWindowHwnd,
                $"Element #{tracked.Id} (\"{tracked.Name}\") is occluded at ({clickPx},{clickPy}) by {occluder}. Dismiss or commit the covering popup (e.g., Tab, Enter, or Escape) before clicking.");
        }

        return new ResolvedLiveElement(
            Success: true,
            IsOccluded: false,
            clickPx,
            clickPy,
            clipped,
            tracked.Name,
            tracked.ControlType,
            tracked.IsEditable,
            tracked.TargetWindowHwnd,
            string.Empty,
            IsPassword: SafeIsPassword(liveEl));
    }

    private FocusVerificationResult CheckFocusMatchesTargetOnMta(TrackedUiElement tracked, Rect clickedLiveBounds)
    {
        AutomationElement? focused = null;
        try
        {
            focused = AutomationElement.FocusedElement;
        }
        catch
        {
            return new FocusVerificationResult(false, null, "Unable to query UIA FocusedElement.");
        }

        if (focused is null)
        {
            return new FocusVerificationResult(false, null, "No UIA FocusedElement reported.");
        }

        FocusedUiSummary? actualSummary = BuildFocusedSummary(focused, matchedId: null);
        int[]? focusRid = TryGetRuntimeId(focused);

        // 1. Direct RuntimeId match
        if (RuntimeIdsEqual(focusRid, tracked.RuntimeId))
        {
            return new FocusVerificationResult(true, actualSummary, "Direct RuntimeId match.");
        }

        var walker = TreeWalker.ControlViewWalker;

        // 2. Focused element is a descendant of target (e.g. inner paragraph inside Gmail contenteditable Message Body)
        AutomationElement? cursor = focused;
        for (int depth = 0; depth < 7 && cursor is not null; depth++)
        {
            if (RuntimeIdsEqual(TryGetRuntimeId(cursor), tracked.RuntimeId))
            {
                return new FocusVerificationResult(true, actualSummary, "Focused descendant of target.");
            }

            cursor = SafeWalk(() => walker.GetParent(cursor));
        }

        // 3. aria-activedescendant pattern: target is a ComboBox/Edit (such as Gmail "To") and focus is reported on
        // an autocomplete option (ControlType.ListItem / DataItem / MenuItem) inside a popup List / Menu.
        if (tracked.IsEditable)
        {
            var focusCt = SafeGetControlType(focused);
            string focusRole = (actualSummary?.Role ?? string.Empty).ToLowerInvariant();
            bool isOptionLike = focusCt is not null &&
                                (focusCt.Id == ControlType.ListItem.Id
                                 || focusCt.Id == ControlType.DataItem.Id
                                 || focusCt.Id == ControlType.MenuItem.Id)
                             || focusRole is "option" or "list item" or "menuitem";

            if (isOptionLike)
            {
                var (enclosingPopup, _) = FindEnclosingPopupOrDialog(focused, null, walker);
                if (enclosingPopup is not null)
                {
                    var popupCt = SafeGetControlType(enclosingPopup);
                    string popupRole = SafeGetString(() => enclosingPopup.Current.LocalizedControlType).ToLowerInvariant();
                    bool isListOrMenuPopup = (popupCt is not null && (popupCt.Id == ControlType.List.Id || popupCt.Id == ControlType.Menu.Id))
                                          || popupRole is "list" or "listbox" or "menu";
                    if (isListOrMenuPopup)
                    {
                        return new FocusVerificationResult(true, actualSummary, "Active autocomplete listbox option for combobox.");
                    }
                }
            }
        }

        // 4. Spatial + strictly-editable match: handles SPAs (like Gmail's collapsed "Recipients" row) that mount a new
        // <input> DOM node at the clicked coordinates upon click, while REJECTING large enclosing containers (Document/Dialog/Pane)
        // and REJECTING focus stuck in a sibling field!
        Rect focusRect = TryGetValidPhysicalRect(focused);
        if (!focusRect.IsEmpty && actualSummary?.IsEditable == true)
        {
            double targetArea = Math.Max(1.0, clickedLiveBounds.Width * clickedLiveBounds.Height);
            double focusArea = focusRect.Width * focusRect.Height;

            // Reject any enclosing page/dialog container markedly larger than the clicked control!
            bool sizeCompatible = focusArea <= targetArea * 3.2
                               && (clickedLiveBounds.Height >= 80 || focusRect.Height <= Math.Max(clickedLiveBounds.Height * 2.6, 96));

            if (sizeCompatible)
            {
                Rect expandedTarget = clickedLiveBounds;
                expandedTarget.Inflate(12, 8);

                Point focusCenter = new(focusRect.Left + focusRect.Width * 0.5, focusRect.Top + focusRect.Height * 0.5);
                if (expandedTarget.Contains(focusCenter))
                {
                    return new FocusVerificationResult(true, actualSummary, "Editable focus mounted within clicked target bounds.");
                }

                Rect overlap = Rect.Intersect(expandedTarget, focusRect);
                if (!overlap.IsEmpty)
                {
                    double overlapArea = overlap.Width * overlap.Height;
                    double unionArea = Math.Max(1.0, targetArea + focusArea - overlapArea);
                    if (overlapArea / unionArea >= 0.30)
                    {
                        return new FocusVerificationResult(true, actualSummary, "Editable focus matches target IoU.");
                    }
                }
            }
        }

        string actualDesc = actualSummary?.FormatShort() ?? "unknown element";
        return new FocusVerificationResult(
            Verified: false,
            ActualFocus: actualSummary,
            Reason: $"Focus remained on {actualDesc} instead of #{tracked.Id} \"{tracked.Name}\".");
    }

    private FocusedUiSummary? QueryLiveFocusOnMta()
    {
        try
        {
            AutomationElement? focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return null;
            }

            int[]? rid = TryGetRuntimeId(focused);
            int? matchedId = null;
            lock (_snapshotLock)
            {
                foreach (var kv in _currentElements)
                {
                    if (RuntimeIdsEqual(rid, kv.Value.RuntimeId))
                    {
                        matchedId = kv.Key;
                        break;
                    }
                }
            }

            return BuildFocusedSummary(focused, matchedId);
        }
        catch
        {
            return null;
        }
    }

    private PointHitTestSummary HitTestPhysicalPointOnMta(int physicalX, int physicalY)
    {
        AutomationElement? hit = SafeFromPoint(physicalX, physicalY);
        if (hit is null)
        {
            return new PointHitTestSummary(false, null, string.Empty, string.Empty, Rect.Empty, IsCrowdedOrTiny: true);
        }

        var walker = TreeWalker.ControlViewWalker;
        AutomationElement? interactive = AscendToInteractiveElement(hit, walker, maxClimb: 4);
        AutomationElement target = interactive ?? hit;

        Rect rect = TryGetValidPhysicalRect(target);
        string ctName = GetFriendlyControlTypeName(SafeGetControlType(target));
        string name = SanitizeLabel(GetBestElementLabel(target), 60);
        int[]? rid = TryGetRuntimeId(target);

        int? matchedId = null;
        lock (_snapshotLock)
        {
            foreach (var kv in _currentElements)
            {
                if (RuntimeIdsEqual(rid, kv.Value.RuntimeId))
                {
                    matchedId = kv.Key;
                    break;
                }
            }
        }

        bool isInteractive = interactive is not null;
        bool isGroundedControl = matchedId.HasValue
                              || (isInteractive && !string.IsNullOrWhiteSpace(name) && !rect.IsEmpty && rect.Width >= 16 && rect.Height >= 16);
        bool isMicroTarget = rect.IsEmpty || rect.Height < 15 || rect.Width < 15;

        return new PointHitTestSummary(
            HitInteractiveControl: isInteractive,
            MatchedSnapshotElementId: matchedId,
            ControlType: ctName,
            Name: name,
            PhysicalBounds: rect,
            IsCrowdedOrTiny: !isGroundedControl || isMicroTarget);
    }

    private static bool IsHitCompatibleWithTarget(
        AutomationElement hit,
        AutomationElement target,
        Rect targetBounds,
        TrackedUiElement tracked)
    {
        int[]? targetRid = TryGetRuntimeId(target);
        if (RuntimeIdsEqual(TryGetRuntimeId(hit), targetRid))
        {
            return true;
        }

        var walker = TreeWalker.ControlViewWalker;

        // Check if hit is inside target (common when clicking an icon/span inside a button or input)
        bool targetIsPopupItem = tracked.ControlType is "ListItem" or "MenuItem" or "DataItem"
                              || (tracked.Role ?? string.Empty).ToLowerInvariant() is "option" or "list item" or "menuitem";

        AutomationElement? cursor = hit;
        for (int i = 0; i < 6 && cursor is not null; i++)
        {
            if (RuntimeIdsEqual(TryGetRuntimeId(cursor), targetRid))
            {
                return true;
            }

            // Use ControlType IDs first (plus exact localized roles) to catch popup lists/menus occluding an underlying input!
            if (!targetIsPopupItem)
            {
                var cursorCt = SafeGetControlType(cursor);
                string role = SafeGetString(() => cursor.Current.LocalizedControlType).Trim().ToLowerInvariant();
                bool isPopupListOrMenu = (cursorCt is not null &&
                                          (cursorCt.Id == ControlType.List.Id
                                           || cursorCt.Id == ControlType.Menu.Id
                                           || cursorCt.Id == ControlType.ListItem.Id
                                           || cursorCt.Id == ControlType.MenuItem.Id))
                                      || role is "listbox" or "menu" or "option";

                if (isPopupListOrMenu)
                {
                    Rect occluderRect = TryGetValidPhysicalRect(cursor);
                    if (!occluderRect.IsEmpty && !RuntimeIdsEqual(TryGetRuntimeId(cursor), targetRid))
                    {
                        return false;
                    }
                }
            }

            cursor = SafeWalk(() => walker.GetParent(cursor));
        }

        // Check if target is inside hit (common when FromPoint returns outer wrapper pane of a native control)
        cursor = target;
        for (int i = 0; i < 4 && cursor is not null; i++)
        {
            if (RuntimeIdsEqual(TryGetRuntimeId(cursor), TryGetRuntimeId(hit)))
            {
                return true;
            }

            cursor = SafeWalk(() => walker.GetParent(cursor));
        }

        // Strict geometry + identical 72-char label check when Chromium wraps an input in an identically-named container
        Rect hitRect = TryGetValidPhysicalRect(hit);
        if (!hitRect.IsEmpty && !Rect.Intersect(hitRect, targetBounds).IsEmpty)
        {
            double hitArea = hitRect.Width * hitRect.Height;
            double targetArea = Math.Max(1.0, targetBounds.Width * targetBounds.Height);
            if (hitArea <= targetArea * 2.5)
            {
                string hitName = SanitizeLabel(GetBestElementLabel(hit), 72);
                if (!string.IsNullOrEmpty(tracked.Name)
                    && hitName.Equals(tracked.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private TrackedUiElement? FindUnusedPlaceholder() => null;

    private AutomationElement? TryReResolveByFingerprint(TrackedUiElement tracked)
    {
        if (string.IsNullOrWhiteSpace(tracked.Name) || tracked.TargetWindowHwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var root = AutomationElement.FromHandle(tracked.TargetWindowHwnd);
            var cond = new PropertyCondition(AutomationElement.NameProperty, tracked.Name);
            var matches = root.FindAll(TreeScope.Descendants, cond);
            AutomationElement? uniqueMatch = null;

            for (int i = 0; i < matches.Count; i++)
            {
                var candidate = matches[i];
                string ctName = GetFriendlyControlTypeName(SafeGetControlType(candidate));
                if (!ctName.Equals(tracked.ControlType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Rect r = TryGetValidPhysicalRect(candidate);
                if (r.IsEmpty)
                {
                    continue;
                }

                double dx = Math.Abs((r.Left + r.Width * 0.5) - (tracked.SnapshotPhysicalBounds.Left + tracked.SnapshotPhysicalBounds.Width * 0.5));
                double dy = Math.Abs((r.Top + r.Height * 0.5) - (tracked.SnapshotPhysicalBounds.Top + tracked.SnapshotPhysicalBounds.Height * 0.5));
                if (dx <= 320 && dy <= 320)
                {
                    if (uniqueMatch is not null)
                    {
                        // Ambiguous duplicate controls — refuse to guess.
                        return null;
                    }

                    uniqueMatch = candidate;
                }
            }

            return uniqueMatch;
        }
        catch
        {
            return null;
        }
    }

    private void WakeChromiumRenderWidgets(IntPtr topHwnd, CancellationToken ct)
    {
        IntPtr child = IntPtr.Zero;
        for (int i = 0; i < 16; i++)
        {
            child = NativeMethods.FindWindowEx(topHwnd, child, "Chrome_RenderWidgetHostHWND", null);
            if (child == IntPtr.Zero)
            {
                break;
            }

            if (!NativeMethods.IsWindowVisible(child))
            {
                continue;
            }

            Guid iid = IID_IAccessible;
            try
            {
                NativeMethods.AccessibleObjectFromWindow(child, NativeMethods.OBJID_CLIENT, ref iid, out _);
            }
            catch
            {
                // Ignore transient oleacc errors.
            }

            bool firstWake;
            lock (_snapshotLock)
            {
                firstWake = _wokenRenderWidgets.Add(child);
            }

            if (firstWake)
            {
                // Give Chromium up to ~650ms on first encounter to materialize its web Document accessibility subtree.
                var wakeSw = Stopwatch.StartNew();
                while (wakeSw.ElapsedMilliseconds < 650 && !ct.IsCancellationRequested)
                {
                    try
                    {
                        var renderEl = AutomationElement.FromHandle(child);
                        if (TreeWalker.ControlViewWalker.GetFirstChild(renderEl) is not null)
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }

                    Thread.Sleep(80);
                }
            }
        }
    }

    private static bool IsChromiumTopWindow(IntPtr hwnd)
    {
        string cls = NativeMethods.GetWindowClassName(hwnd);
        return cls.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase);
    }

    private static AutomationElement? FindChromiumDocumentElement(IntPtr topHwnd, AutomationElement root)
    {
        IntPtr renderHwnd = NativeMethods.FindWindowEx(topHwnd, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
        if (renderHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(renderHwnd))
        {
            try
            {
                var renderEl = AutomationElement.FromHandle(renderHwnd);
                if (SafeGetControlType(renderEl)?.Id == ControlType.Document.Id)
                {
                    return renderEl;
                }

                var docInRender = renderEl.FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                if (docInRender is not null)
                {
                    return docInRender;
                }
            }
            catch
            {
                // Fall back to root search below.
            }
        }

        try
        {
            return root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        }
        catch
        {
            return null;
        }
    }

    private static void WalkBrowserToolbarCompact(
        AutomationElement root,
        TreeWalker walker,
        int maxToolbarItems,
        Action<AutomationElement, string?> collect,
        CancellationToken ct)
    {
        int collected = 0;
        var queue = new Queue<(AutomationElement Node, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;

        while (queue.Count > 0 && collected < maxToolbarItems && visited++ < 140)
        {
            ct.ThrowIfCancellationRequested();
            var (node, depth) = queue.Dequeue();

            var ctrlType = SafeGetControlType(node);
            if (ctrlType?.Id == ControlType.Document.Id)
            {
                // Stop before entering web content; web content is handled by Scope 2.
                continue;
            }

            if (depth > 0 && ctrlType is not null &&
                (ctrlType.Id == ControlType.Edit.Id || ctrlType.Id == ControlType.Button.Id || ctrlType.Id == ControlType.TabItem.Id))
            {
                string name = GetBestElementLabel(node);
                // Prioritize address bar (Edit) and primary navigation/selected tab
                if (ctrlType.Id == ControlType.Edit.Id
                    || name.Contains("Address", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Search", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Reload", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Back", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("New Tab", StringComparison.OrdinalIgnoreCase))
                {
                    collect(node, "BrowserBar");
                    collected++;
                }
            }

            if (depth >= 5)
            {
                continue;
            }

            AutomationElement? child = SafeWalk(() => walker.GetFirstChild(node));
            int sib = 0;
            while (child is not null && sib++ < 30)
            {
                queue.Enqueue((child, depth + 1));
                child = SafeWalk(() => walker.GetNextSibling(child));
            }
        }
    }

    private static void WalkDocumentReversePortalsFirst(
        AutomationElement webDoc,
        TreeWalker walker,
        int maxNodes,
        long deadlineMs,
        Stopwatch sw,
        Action<AutomationElement, string?> collect,
        CancellationToken ct)
    {
        // Explore top-level children of webDoc from LastChild -> PreviousSibling, fully exploring each portal/dialog
        // subtree BEFORE expanding large main-content siblings (so Gmail Compose's entire To/Subject/Body/Send form
        // is collected before 500 inbox rows!).
        var topChildrenReverse = new List<AutomationElement>();
        AutomationElement? tail = SafeWalk(() => walker.GetLastChild(webDoc));
        int topSiblings = 0;
        while (tail is not null && topSiblings++ < 60)
        {
            ct.ThrowIfCancellationRequested();
            topChildrenReverse.Add(tail);
            tail = SafeWalk(() => walker.GetPreviousSibling(tail));
        }

        int totalVisited = 0;

        // Pass 1: Portals / dialogs / floating popups at the tail of <body> first
        var deferredBranches = new List<AutomationElement>();
        foreach (var branch in topChildrenReverse)
        {
            if (totalVisited >= maxNodes || sw.ElapsedMilliseconds >= deadlineMs)
            {
                break;
            }

            string? popupLabel = DetectPopupLabelIfAny(branch);
            if (popupLabel is not null)
            {
                totalVisited += WalkBranchBounded(branch, popupLabel, walker, maxBranchNodes: 200, deadlineMs, sw, collect, ct);
            }
            else
            {
                deferredBranches.Add(branch);
            }
        }

        // Pass 2: Remaining top-level branches in reverse order (still prioritizing newly appended tail containers)
        foreach (var branch in deferredBranches)
        {
            if (totalVisited >= maxNodes || sw.ElapsedMilliseconds >= deadlineMs)
            {
                break;
            }

            int remaining = maxNodes - totalVisited;
            totalVisited += WalkBranchBounded(branch, inheritedContainer: null, walker, Math.Min(260, remaining), deadlineMs, sw, collect, ct);
        }
    }

    private static int WalkBranchBounded(
        AutomationElement branchRoot,
        string? inheritedContainer,
        TreeWalker walker,
        int maxBranchNodes,
        long deadlineMs,
        Stopwatch sw,
        Action<AutomationElement, string?> collect,
        CancellationToken ct)
    {
        var queue = new Queue<(AutomationElement Node, string? Container, int Depth)>();
        queue.Enqueue((branchRoot, inheritedContainer, 1));
        int visited = 0;

        while (queue.Count > 0 && visited < maxBranchNodes && sw.ElapsedMilliseconds < deadlineMs)
        {
            ct.ThrowIfCancellationRequested();
            var (curr, containerIn, depth) = queue.Dequeue();
            visited++;

            string? container = containerIn ?? DetectPopupLabelIfAny(curr);
            collect(curr, container);

            if (depth >= 16)
            {
                continue;
            }

            // If this node isn't itself a dialog yet and depth <= 2, walk children in reverse to find nested portal roots quickly;
            // inside a dialog (or depth > 2), walk in natural order so form fields list top-to-bottom (To -> Subject -> Body -> Send).
            bool reverse = container is null && depth <= 2;
            AutomationElement? child = SafeWalk(() => reverse ? walker.GetLastChild(curr) : walker.GetFirstChild(curr));
            int sibs = 0;
            while (child is not null && sibs++ < 80)
            {
                queue.Enqueue((child, container, depth + 1));
                var c = child;
                child = SafeWalk(() => reverse ? walker.GetPreviousSibling(c) : walker.GetNextSibling(c));
            }
        }

        return visited;
    }

    private static void WalkSubtreeBounded(
        AutomationElement subtreeRoot,
        TreeWalker walker,
        bool reverseChildren,
        int maxNodes,
        long deadlineMs,
        Stopwatch sw,
        string? containerLabel,
        Action<AutomationElement, string?> collect,
        CancellationToken ct)
    {
        var queue = new Queue<(AutomationElement Node, string? Container)>();
        queue.Enqueue((subtreeRoot, containerLabel));
        int visited = 0;

        while (queue.Count > 0 && visited < maxNodes && sw.ElapsedMilliseconds < deadlineMs)
        {
            ct.ThrowIfCancellationRequested();
            var (curr, inherited) = queue.Dequeue();
            visited++;

            string? container = inherited ?? DetectPopupLabelIfAny(curr);
            if (!AreSameElement(curr, subtreeRoot))
            {
                collect(curr, container);
            }

            if (reverseChildren && visited <= 3)
            {
                AutomationElement? child = SafeWalk(() => walker.GetLastChild(curr));
                int sib = 0;
                while (child is not null && sib++ < 100)
                {
                    queue.Enqueue((child, container));
                    child = SafeWalk(() => walker.GetPreviousSibling(child));
                }
            }
            else
            {
                AutomationElement? child = SafeWalk(() => walker.GetFirstChild(curr));
                int sib = 0;
                while (child is not null && sib++ < 100)
                {
                    queue.Enqueue((child, container));
                    child = SafeWalk(() => walker.GetNextSibling(child));
                }
            }
        }
    }

    private static void WalkImmediateChildren(
        AutomationElement parent,
        TreeWalker walker,
        bool reverse,
        int maxChildren,
        string? containerLabel,
        Action<AutomationElement, string?> collect,
        CancellationToken ct)
    {
        AutomationElement? child = SafeWalk(() => reverse ? walker.GetLastChild(parent) : walker.GetFirstChild(parent));
        int count = 0;
        while (child is not null && count++ < maxChildren)
        {
            ct.ThrowIfCancellationRequested();
            collect(child, containerLabel);
            var currentChild = child;
            child = SafeWalk(() => reverse ? walker.GetPreviousSibling(currentChild) : walker.GetNextSibling(currentChild));
        }
    }

    private static bool TryBuildElementEntry(
        AutomationElement element,
        int snapshotId,
        IntPtr targetHwnd,
        ScreenScaleMap scaleMap,
        Rect clipBounds,
        string? containerLabel,
        int[]? focusedRuntimeId,
        int assignedId,
        HashSet<string> seenRuntimeIds,
        HashSet<string> seenSpatialKeys,
        out UiElementInfo? info,
        out TrackedUiElement? tracked)
    {
        info = null;
        tracked = null;

        ControlType? controlType;
        Rect rect;
        bool isOffscreen;
        bool isEnabled;
        string localizedRole;

        try
        {
            var current = element.Current;
            controlType = current.ControlType;
            isOffscreen = current.IsOffscreen;
            isEnabled = current.IsEnabled;
            rect = current.BoundingRectangle;
            localizedRole = current.LocalizedControlType ?? string.Empty;
        }
        catch
        {
            return false;
        }

        if (controlType is null)
        {
            return false;
        }

        string roleLower = localizedRole.Trim().ToLowerInvariant();
        bool roleIsInteractive = roleLower is "textbox" or "combobox" or "searchbox" or "button" or "option" or "tab" or "menuitem" or "link";

        // Skip full-page root Document nodes (only keep editable sub-documents / rich-text editors!)
        if (controlType.Id == ControlType.Document.Id)
        {
            if (rect.Width > clipBounds.Width * 0.92 && rect.Height > clipBounds.Height * 0.80)
            {
                return false;
            }
        }

        if (!InteractiveControlTypeIds.Contains(controlType.Id) && !roleIsInteractive)
        {
            return false;
        }

        if (isOffscreen || !isEnabled || rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height))
        {
            return false;
        }

        if (rect.Width < 4 || rect.Height < 4 || !rect.IntersectsWith(clipBounds))
        {
            return false;
        }

        Rect clipped = Rect.Intersect(rect, clipBounds);
        if (clipped.IsEmpty || clipped.Width < 3 || clipped.Height < 3)
        {
            return false;
        }

        int[]? rid = TryGetRuntimeId(element);
        if (rid is { Length: > 0 })
        {
            string ridKey = string.Join('.', rid);
            if (!seenRuntimeIds.Add(ridKey))
            {
                return false;
            }
        }

        string cleanName = SanitizeLabel(GetBestElementLabel(element), 72);
        string shortType = GetFriendlyControlTypeName(controlType);

        bool isEditable = IsControlEditable(controlType, roleLower, element);
        if (string.IsNullOrEmpty(cleanName) && !isEditable)
        {
            return false;
        }

        var (mx, my, mw, mh) = scaleMap.PhysicalRectToModel(
            clipped.Left,
            clipped.Top,
            clipped.Width,
            clipped.Height);

        string spatialKey = $"{shortType}|{cleanName}|{mx / 4}|{my / 4}";
        if (!seenSpatialKeys.Add(spatialKey))
        {
            return false;
        }

        string? roleOut = !string.IsNullOrWhiteSpace(roleLower)
                       && !roleLower.Equals(shortType, StringComparison.OrdinalIgnoreCase)
            ? SanitizeLabel(roleLower, 24)
            : null;

        string? cleanContainer = string.IsNullOrWhiteSpace(containerLabel)
            ? null
            : SanitizeLabel(containerLabel, 36);

        bool isFocused = RuntimeIdsEqual(rid, focusedRuntimeId);

        info = new UiElementInfo
        {
            Id = assignedId,
            Name = cleanName,
            ControlType = shortType,
            Role = roleOut,
            Container = cleanContainer,
            Focused = isFocused,
            X = mx,
            Y = my,
            Width = mw,
            Height = mh
        };

        tracked = new TrackedUiElement
        {
            Id = assignedId,
            SnapshotId = snapshotId,
            Element = element,
            RuntimeId = rid,
            Name = cleanName,
            ControlType = shortType,
            Role = roleOut,
            Container = cleanContainer,
            IsEditable = isEditable,
            SnapshotPhysicalBounds = clipped,
            TargetWindowHwnd = targetHwnd
        };

        return true;
    }

    private static (AutomationElement? PopupElement, string? Label) FindEnclosingPopupOrDialog(
        AutomationElement start,
        AutomationElement? stopAtRoot,
        TreeWalker walker)
    {
        AutomationElement? cursor = start;
        for (int depth = 0; depth < 11 && cursor is not null; depth++)
        {
            if (stopAtRoot is not null && AreSameElement(cursor, stopAtRoot))
            {
                break;
            }

            string? popupLabel = DetectPopupLabelIfAny(cursor);
            if (popupLabel is not null)
            {
                return (cursor, popupLabel);
            }

            cursor = SafeWalk(() => walker.GetParent(cursor));
        }

        return (null, null);
    }

    private static string? DetectPopupLabelIfAny(AutomationElement element)
    {
        var ct = SafeGetControlType(element);
        string role = SafeGetString(() => element.Current.LocalizedControlType).Trim().ToLowerInvariant();

        // Use ControlType IDs first, plus exact ARIA/localized dialog/popup names (never Contains("menu") which matches "menu item"!)
        bool isDialogOrPopup = (ct is not null &&
                                (ct.Id == ControlType.Window.Id
                                 || ct.Id == ControlType.Menu.Id
                                 || ct.Id == ControlType.ToolTip.Id))
                            || role is "dialog" or "alert dialog" or "alertdialog" or "listbox" or "menu" or "popover";

        if (!isDialogOrPopup)
        {
            return null;
        }

        string name = SanitizeLabel(SafeGetString(() => element.Current.Name), 36);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return !string.IsNullOrWhiteSpace(role) ? role : "Dialog";
    }

    private static AutomationElement? AscendToInteractiveElement(
        AutomationElement leaf,
        TreeWalker walker,
        int maxClimb)
    {
        AutomationElement? cursor = leaf;
        for (int i = 0; i <= maxClimb && cursor is not null; i++)
        {
            var ct = SafeGetControlType(cursor);
            if (ct is not null && InteractiveControlTypeIds.Contains(ct.Id) && ct.Id != ControlType.Document.Id)
            {
                return cursor;
            }

            string role = SafeGetString(() => cursor.Current.LocalizedControlType).ToLowerInvariant();
            if (role is "textbox" or "combobox" or "button" or "option" or "link" or "tab" or "menuitem")
            {
                return cursor;
            }

            cursor = SafeWalk(() => walker.GetParent(cursor));
        }

        return null;
    }

    private static FocusedUiSummary? BuildFocusedSummary(AutomationElement? focused, int? matchedId)
    {
        if (focused is null)
        {
            return null;
        }

        var ct = SafeGetControlType(focused);
        string ctName = GetFriendlyControlTypeName(ct);
        string role = SanitizeLabel(SafeGetString(() => focused.Current.LocalizedControlType), 28);
        string name = SanitizeLabel(GetBestElementLabel(focused), 64);
        bool editable = IsControlEditable(ct, role.ToLowerInvariant(), focused);

        return new FocusedUiSummary
        {
            ElementId = matchedId,
            ControlType = ctName,
            Role = string.IsNullOrWhiteSpace(role) ? null : role,
            Name = name,
            IsEditable = editable,
            IsPassword = SafeIsPassword(focused)
        };
    }

    private static bool SafeIsPassword(AutomationElement element)
    {
        try
        {
            return element.Current.IsPassword;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsControlEditable(ControlType? ct, string roleLower, AutomationElement element)
    {
        if (ct is not null && (ct.Id == ControlType.Edit.Id || ct.Id == ControlType.ComboBox.Id))
        {
            return true;
        }

        if (roleLower is "edit" or "combo box" or "combobox" or "textbox" or "searchbox" or "search box")
        {
            return true;
        }

        // Support native document editors, terminals, and consoles (Word, RichEdit, Scintilla, Windows Terminal, conhost)
        string cls = SafeGetString(() => element.Current.ClassName);
        if (cls is "_WwG" or "RichEditD2DPT" or "RichEdit20W" or "RICHEDIT50W" or "Scintilla"
                or "TermControl" or "WpTermControl" or "CASCADIA_HOSTING_WINDOW_CLASS" or "ConsoleWindowClass")
        {
            return true;
        }

        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vp) && vp is ValuePattern valPat)
            {
                if (valPat.Current.IsReadOnly)
                {
                    return false;
                }

                if (ct?.Id != ControlType.Slider.Id && ct?.Id != ControlType.ScrollBar.Id && ct?.Id != ControlType.ProgressBar.Id)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore pattern query errors.
        }

        if (ct is not null && ct.Id == ControlType.Document.Id)
        {
            // Distinguish an editable rich-text sub-document (Word canvas, email body) from a read-only browser full-page RootWebArea
            string name = GetBestElementLabel(element);
            if (name.Contains("Body", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Message", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Editor", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("Word", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryReadValueOnMta(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vp) && vp is ValuePattern valPat)
            {
                return valPat.Current.Value;
            }

            if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? tp) && tp is TextPattern textPat)
            {
                string txt = textPat.DocumentRange.GetText(240);
                return txt?.Trim();
            }
        }
        catch
        {
            // Ignore providers without Value/Text readback.
        }

        return null;
    }

    private static AutomationElement? TryGetExternalFocusedElement(uint expectedPid)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return null;
            }

            int fPid = focused.Current.ProcessId;
            if (fPid == Environment.ProcessId)
            {
                return null;
            }

            if (expectedPid != 0 && fPid != (int)expectedPid)
            {
                return null;
            }

            return focused;
        }
        catch
        {
            return null;
        }
    }

    private static bool BelongsToTargetProcess(AutomationElement element, uint targetPid)
    {
        if (targetPid == 0)
        {
            return true;
        }

        try
        {
            int pid = element.Current.ProcessId;
            return pid == (int)targetPid && pid != Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<T> RunOnMtaWithTimeoutAsync<T>(
        Func<T> work,
        TimeSpan timeout,
        Func<T> fallbackFactory,
        CancellationToken ct)
    {
        // Dedicated MTA ThreadPool execution isolated from WPF's STA UI thread, bounded by timeout.
        var task = Task.Factory.StartNew(
            work,
            ct,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

        var completed = await Task.WhenAny(task, Task.Delay(timeout, ct));
        if (completed == task)
        {
            try
            {
                return await task;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return fallbackFactory();
            }
        }

        return fallbackFactory();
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

    private static Rect TryGetValidPhysicalRect(AutomationElement element)
    {
        try
        {
            var cur = element.Current;
            if (cur.IsOffscreen)
            {
                return Rect.Empty;
            }

            Rect r = cur.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Width) || double.IsInfinity(r.Height) || r.Width < 2 || r.Height < 2)
            {
                return Rect.Empty;
            }

            return r;
        }
        catch
        {
            return Rect.Empty;
        }
    }

    private static AutomationElement? SafeFromPoint(double x, double y)
    {
        try
        {
            return AutomationElement.FromPoint(new Point(x, y));
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement? SafeWalk(Func<AutomationElement?> step)
    {
        try
        {
            return step();
        }
        catch
        {
            return null;
        }
    }

    private static ControlType? SafeGetControlType(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType;
        }
        catch
        {
            return null;
        }
    }

    private static bool SafeGetBool(Func<bool> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return false;
        }
    }

    private static int[]? TryGetRuntimeId(AutomationElement? element)
    {
        if (element is null)
        {
            return null;
        }

        try
        {
            return element.GetRuntimeId();
        }
        catch
        {
            return null;
        }
    }

    private static bool RuntimeIdsEqual(int[]? a, int[]? b)
    {
        if (a is null || b is null || a.Length == 0 || a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreSameElement(AutomationElement? a, AutomationElement? b) =>
        RuntimeIdsEqual(TryGetRuntimeId(a), TryGetRuntimeId(b));

    private static string GetBestElementLabel(AutomationElement element)
    {
        string raw = SafeGetString(() => element.Current.Name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = SafeGetString(() => element.Current.HelpText);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = SafeGetString(() => element.Current.AutomationId);
        }

        return raw;
    }

    private static string GetFriendlyControlTypeName(ControlType? ct)
    {
        if (ct is null)
        {
            return "Control";
        }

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
        var sb = new StringBuilder(Math.Min(span.Length, maxLen));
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
