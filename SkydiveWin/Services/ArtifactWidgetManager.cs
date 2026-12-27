using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

/// <summary>
/// Manages the lifecycle, shared UI-thread WebView2 environment, window-anchoring, safe placement,
/// temporary click-evasion, and cleanup of Phase 4 onscreen interactive artifact windows.
/// </summary>
public sealed class ArtifactWidgetManager : IArtifactPresenter, IDisposable
{
    public const int MaxConcurrentWidgets = 3;
    private const string AnchorOwnerKey = "artifacts";

    private readonly Dispatcher _dispatcher;
    private readonly WindowAnchorTracker _anchorTracker;
    private readonly bool _ownsAnchorTracker;
    private readonly Func<bool> _canCreateGraphicsDevice;
    private readonly List<ArtifactWidgetWindow> _openWidgets = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _openWidgetHandles = new();
    private IOverlayPresenter? _overlayPresenter;
    private Func<ScreenScaleMap>? _scaleMapProvider;
    private Task<CoreWebView2Environment>? _envInitTask;
    private bool _disposed;

    public bool IsRuntimeAvailable { get; }

    /// <summary>
    /// False while no Direct3D 9 device can be created, such as in a disconnected Remote Desktop session.
    /// Evaluated per call because the display can attach or detach while Navigator runs.
    /// </summary>
    public bool IsDisplayAvailable => _canCreateGraphicsDevice();

    public int ActiveArtifactCount => _openWidgets.Count;
    public event Action<int>? ActiveArtifactCountChanged;

    public ArtifactWidgetManager(
        Dispatcher dispatcher,
        WindowAnchorTracker? sharedAnchorTracker = null,
        Func<bool>? canCreateGraphicsDevice = null)
    {
        _dispatcher = dispatcher;
        _canCreateGraphicsDevice = canCreateGraphicsDevice ?? Direct3D9Probe.CanCreateDevice;
        IsRuntimeAvailable = CheckWebView2RuntimeAvailable();
        _ownsAnchorTracker = sharedAnchorTracker is null;
        _anchorTracker = sharedAnchorTracker ?? new WindowAnchorTracker();
        _anchorTracker.WindowPositionChanged += OnAnchoredWindowPositionChanged;
        _anchorTracker.WindowClosed += OnAnchoredWindowClosed;
    }

    public void AttachBridgeTargets(IOverlayPresenter overlayPresenter, Func<ScreenScaleMap> scaleMapProvider)
    {
        _overlayPresenter = overlayPresenter;
        _scaleMapProvider = scaleMapProvider;
    }

    /// <summary>
    /// Thread-safe lock-free check used by the WH_KEYBOARD_LL hook to avoid swallowing Ctrl+Shift+C
    /// while the user is interacting with an open ArtifactWidgetWindow.
    /// </summary>
    public bool IsArtifactWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _openWidgetHandles.IsEmpty)
        {
            return false;
        }

        if (_openWidgetHandles.ContainsKey(hwnd))
        {
            return true;
        }

        IntPtr root = NativeMethods.GetRootWindow(hwnd);
        return root != IntPtr.Zero && _openWidgetHandles.ContainsKey(root);
    }

    /// <summary>
    /// Pre-warms the shared CoreWebView2Environment on the WPF STA UI thread at background priority
    /// so COM apartment affinity is respected and the first interactive artifact opens swiftly.
    /// </summary>
    public void PrewarmEnvironmentInBackground()
    {
        if (!IsRuntimeAvailable || _disposed)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            string rootDir = GetProfileRootDirectory();
            CleanupStaleProcessProfiles(rootDir);

            if (_disposed)
            {
                return;
            }

            _dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await GetOrCreateEnvironmentOnUiThreadAsync();
                }
                catch
                {
                    // Ignore prewarm failures; RenderArtifactAsync will surface any real error.
                }
            }, DispatcherPriority.Background);
        });
    }

    public async Task<ArtifactRenderResult> RenderArtifactAsync(ArtifactRenderRequest request, CancellationToken ct)
    {
        string id = ArtifactHtmlSandbox.NormalizeId(request.Id);
        string title = ArtifactHtmlSandbox.SanitizeTitle(request.Title);

        if (!IsRuntimeAvailable)
        {
            return new ArtifactRenderResult(
                false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                "WebView2 Runtime is not installed on this device.");
        }

        var (valid, validationErr) = ArtifactHtmlSandbox.ValidateHtmlPayload(request.Html);
        if (!valid)
        {
            return new ArtifactRenderResult(
                false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                validationErr);
        }

        return await await _dispatcher.InvokeAsync(async () =>
        {
            if (_disposed)
            {
                return new ArtifactRenderResult(false, id, title, 0, 0, 0, 0, Array.Empty<string>(), "Navigator is closing.");
            }

            // Creating a widget window without a Direct3D 9 device crashes the process from inside WebView2's Loaded handler.
            bool isOpen = _openWidgets.Any(w => w.WidgetId.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (!isOpen && !IsDisplayAvailable)
            {
                return new ArtifactRenderResult(
                    false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                    "Interactive views need an active display. The Windows session appears to be locked or disconnected; sign in and try again.");
            }

            CoreWebView2Environment env;
            try
            {
                env = await GetOrCreateEnvironmentOnUiThreadAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ArtifactRenderResult(
                    false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                    $"Could not initialize interactive view runtime: {ex.Message}");
            }

            if (_disposed)
            {
                return new ArtifactRenderResult(false, id, title, 0, 0, 0, 0, Array.Empty<string>(), "Navigator is closing.");
            }

            ArtifactWidgetWindow? existing = _openWidgets.FirstOrDefault(w => w.WidgetId.Equals(id, StringComparison.OrdinalIgnoreCase));
            ArtifactWidgetWindow window;
            bool isNew = existing is null;

            if (existing is not null)
            {
                window = existing;
                window.UpdateTitle(title);
            }
            else
            {
                while (_openWidgets.Count >= MaxConcurrentWidgets)
                {
                    var oldest = _openWidgets[0];
                    _openWidgets.RemoveAt(0);
                    oldest.Closed -= OnWidgetWindowClosed;
                    oldest.BridgeCommandReceived -= OnWidgetBridgeCommandReceived;
                    if (oldest.Handle != IntPtr.Zero)
                    {
                        _openWidgetHandles.TryRemove(oldest.Handle, out _);
                    }
                    oldest.Close();
                }

                window = new ArtifactWidgetWindow(id, title);
                window.Closed += OnWidgetWindowClosed;
                window.BridgeCommandReceived += OnWidgetBridgeCommandReceived;
                _openWidgets.Add(window);
            }

            var workArea = SystemParameters.WorkArea;
            var dpi = GetDpiScale(window);
            double? reqLeftDip = request.PhysicalX.HasValue ? request.PhysicalX.Value / dpi.X : null;
            double? reqTopDip = request.PhysicalY.HasValue ? request.PhysicalY.Value / dpi.Y : null;
            double reqWidthDip = request.PhysicalWidth.HasValue ? request.PhysicalWidth.Value / dpi.X : ArtifactHtmlSandbox.DefaultWidthDip;
            double reqHeightDip = request.PhysicalHeight.HasValue ? request.PhysicalHeight.Value / dpi.Y : ArtifactHtmlSandbox.DefaultHeightDip;

            if (isNew || request.PhysicalX.HasValue || request.PhysicalWidth.HasValue)
            {
                var (left, top, w, h) = ArtifactHtmlSandbox.ComputeSafePlacement(
                    workArea.Left,
                    workArea.Top,
                    workArea.Width,
                    workArea.Height,
                    reqLeftDip,
                    reqTopDip,
                    reqWidthDip,
                    reqHeightDip,
                    existingWidgetCount: Math.Max(0, _openWidgets.Count - 1));

                window.ApplyProgrammaticPlacement(left, top, w, h);
            }

            bool isLightTheme = ArtifactHtmlSandbox.ResolveIsLightTheme(request.Theme, request.ResolvedLightBackground);
            bool useTransparentBody = request.Appearance != ArtifactAppearance.Window;
            window.ApplyVisualStyle(
                request.Appearance,
                isLightTheme,
                request.SampledBgR,
                request.SampledBgG,
                request.SampledBgB);

            bool preserveUserDetach = !isNew && window.UserExplicitlyDetached && !request.ForceReanchor;
            if (!preserveUserDetach)
            {
                if (request.AnchorWindowHandle != IntPtr.Zero)
                {
                    IntPtr root = NativeMethods.GetRootWindow(request.AnchorWindowHandle);
                    if (root != IntPtr.Zero && _anchorTracker.TrackWindow(root, out int baseDx, out int baseDy, AnchorOwnerKey))
                    {
                        window.SetAnchorState(root, baseDx, baseDy);
                    }
                    else
                    {
                        window.DetachAnchor();
                    }
                }
                else
                {
                    window.DetachAnchor();
                }
            }

            if (!window.IsVisible)
            {
                window.ShowProgrammatically();
            }

            if (window.Handle != IntPtr.Zero)
            {
                _openWidgetHandles[window.Handle] = 1;
            }

            if (isNew)
            {
                NotifyCountChanged();
            }

            IReadOnlyList<string> runtimeErrors;
            try
            {
                runtimeErrors = await window.RenderSandboxedHtmlAsync(env, request.Html, isLightTheme, useTransparentBody, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new ArtifactRenderResult(
                    false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                    "Interactive view was closed before rendering finished.");
            }
            catch (Exception ex)
            {
                return new ArtifactRenderResult(
                    false, id, title, 0, 0, 0, 0, Array.Empty<string>(),
                    $"Interactive view failed to render: {ex.Message}");
            }

            var (pl, pt, pw, ph) = window.GetPhysicalBounds();
            return new ArtifactRenderResult(true, id, title, pl, pt, pw, ph, runtimeErrors);
        });
    }

    public int CloseArtifacts(string? id = null)
    {
        if (_disposed)
        {
            return 0;
        }

        if (!_dispatcher.CheckAccess())
        {
            return _dispatcher.Invoke(() => CloseArtifacts(id));
        }

        List<ArtifactWidgetWindow> toClose;
        if (string.IsNullOrWhiteSpace(id))
        {
            toClose = _openWidgets.ToList();
        }
        else
        {
            string norm = ArtifactHtmlSandbox.NormalizeId(id);
            toClose = _openWidgets
                .Where(w => w.WidgetId.Equals(norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var w in toClose)
        {
            _openWidgets.Remove(w);
            w.Closed -= OnWidgetWindowClosed;
            w.BridgeCommandReceived -= OnWidgetBridgeCommandReceived;
            if (w.Handle != IntPtr.Zero)
            {
                _openWidgetHandles.TryRemove(w.Handle, out _);
            }
            w.Close();
        }

        if (_openWidgets.Count == 0)
        {
            _anchorTracker.UntrackOwner(AnchorOwnerKey);
        }

        if (toClose.Count > 0)
        {
            NotifyCountChanged();
        }

        return toClose.Count;
    }

    /// <summary>
    /// Temporarily hides any interactive widget overlapping the target physical point so SendInput
    /// hits the underlying application cleanly, then restores them in place with anchors intact.
    /// </summary>
    public async Task<IAsyncDisposable?> TemporarilyHideForPointAsync(int physicalX, int physicalY)
    {
        if (_disposed || _openWidgets.Count == 0)
        {
            return null;
        }

        List<ArtifactWidgetWindow> hidden = await _dispatcher.InvokeAsync(() =>
        {
            var list = new List<ArtifactWidgetWindow>();
            foreach (var widget in _openWidgets)
            {
                if (!widget.IsVisible || widget.Handle == IntPtr.Zero || widget.IsClosingOrClosed)
                {
                    continue;
                }

                if (!NativeMethods.GetWindowRect(widget.Handle, out var rect))
                {
                    continue;
                }

                const int pad = 8;
                bool inside = physicalX >= rect.Left - pad
                           && physicalX <= rect.Right + pad
                           && physicalY >= rect.Top - pad
                           && physicalY <= rect.Bottom + pad;
                if (!inside)
                {
                    continue;
                }

                widget.HideForEvasion();
                list.Add(widget);
            }

            return list;
        });

        if (hidden.Count == 0)
        {
            return null;
        }

        await Task.Delay(30);
        return new WidgetVisibilityRestorer(_dispatcher, hidden, () => _disposed);
    }

    private sealed class WidgetVisibilityRestorer : IAsyncDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly List<ArtifactWidgetWindow> _widgets;
        private readonly Func<bool> _isDisposed;
        private int _restored;

        public WidgetVisibilityRestorer(
            Dispatcher dispatcher,
            List<ArtifactWidgetWindow> widgets,
            Func<bool> isDisposed)
        {
            _dispatcher = dispatcher;
            _widgets = widgets;
            _isDisposed = isDisposed;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restored, 1) != 0 || _isDisposed())
            {
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_isDisposed())
                {
                    return;
                }

                foreach (var widget in _widgets)
                {
                    widget.RestoreFromEvasion();
                }
            });
        }
    }

    private void OnWidgetBridgeCommandReceived(ArtifactWidgetWindow widget, ParsedBridgeCommand cmd)
    {
        if (_disposed || widget.IsClosingOrClosed)
        {
            return;
        }

        if (cmd.Kind == WidgetBridgeActionKind.CopyText && !string.IsNullOrEmpty(cmd.CopyText))
        {
            if (cmd.RequiresMultilineConfirmation)
            {
                if (!ShowCaptureExcludedMultilineCopyDialog(widget, cmd.CopyText, cmd.ConfirmPreview ?? cmd.ToastPreview ?? string.Empty))
                {
                    return;
                }
            }

            try
            {
                Clipboard.SetText(cmd.CopyText);
                _overlayPresenter?.ShowToast(
                    "Copied to clipboard",
                    cmd.ToastPreview ?? string.Empty,
                    Models.OverlayAccent.TypeOrKey,
                    durationMs: 3200);
            }
            catch
            {
                // Ignore transient clipboard contention.
            }

            return;
        }

        if (cmd.Kind == WidgetBridgeActionKind.PulseHighlight
            && _overlayPresenter is not null
            && _scaleMapProvider is not null
            && cmd.ModelX.HasValue
            && cmd.ModelY.HasValue)
        {
            // Refuse pulseHighlight unless the widget is anchored to a live window so it can never spoof over unrelated apps.
            if (!widget.IsAnchored
                || widget.AnchorWindowHandle == IntPtr.Zero
                || !NativeMethods.IsWindow(widget.AnchorWindowHandle)
                || !NativeMethods.GetWindowRect(widget.AnchorWindowHandle, out var anchorRect))
            {
                return;
            }

            var scaleMap = _scaleMapProvider();
            var (px, py) = scaleMap.ModelToPhysical(cmd.ModelX.Value, cmd.ModelY.Value);
            int pw;
            int ph;
            if (cmd.ModelWidth.HasValue && cmd.ModelHeight.HasValue)
            {
                (pw, ph) = scaleMap.ModelSizeToPhysical(cmd.ModelWidth.Value, cmd.ModelHeight.Value);
            }
            else
            {
                (pw, ph) = scaleMap.ModelSizeToPhysical(120, 44);
                px -= pw / 2;
                py -= ph / 2;
            }

            if (!WidgetBridgePolicy.TryClampPhysicalRectToAnchor(
                    px, py, pw, ph,
                    anchorRect.Left, anchorRect.Top, anchorRect.Right, anchorRect.Bottom,
                    out int cLeft, out int cTop, out int cW, out int cH))
            {
                return;
            }

            string taggedLabel = WidgetBridgePolicy.FormatTaggedHighlightLabel(widget.WidgetTitle, cmd.Label);
            _overlayPresenter.ShowAnnotation(new Models.AnnotationSpec(
                Id: "bridge-" + Guid.NewGuid().ToString("N")[..8],
                Style: Models.AnnotationStyle.Highlight,
                PhysicalX: cLeft,
                PhysicalY: cTop,
                PhysicalWidth: cW,
                PhysicalHeight: cH,
                FromPhysicalX: null,
                FromPhysicalY: null,
                Label: taggedLabel,
                Body: null,
                Accent: cmd.Accent,
                Persist: false,
                DurationMs: 2400,
                AnchorWindowHandle: widget.AnchorWindowHandle));
        }
    }

    private static bool ShowCaptureExcludedMultilineCopyDialog(
        ArtifactWidgetWindow ownerWidget,
        string fullText,
        string previewText)
    {
        int lineCount = fullText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Length;
        bool approved = false;

        var dialog = new Window
        {
            Title = "Navigator · Confirm Multi-line Copy",
            Width = 460,
            Height = 320,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        dialog.SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(dialog).Handle;
            if (h != IntPtr.Zero)
            {
                NativeMethods.SetWindowDisplayAffinity(h, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            }
        };

        var root = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 14, 16, 14)
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = $"Copy {lineCount} lines from \"{ownerWidget.WidgetTitle}\" to your clipboard?",
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var previewBox = new TextBox
        {
            Text = previewText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x12, 0x20)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(previewBox, 1);
        grid.Children.Add(previewBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            IsDefault = true,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
        };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;

        var copyBtn = new Button
        {
            Content = "Copy to Clipboard",
            Padding = new Thickness(14, 6, 14, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
        };
        copyBtn.Click += (_, _) =>
        {
            approved = true;
            dialog.DialogResult = true;
        };

        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(copyBtn);
        Grid.SetRow(buttons, 2);
        grid.Children.Add(buttons);

        root.Child = grid;
        dialog.Content = root;
        dialog.ShowDialog();
        return approved;
    }

    private void OnWidgetWindowClosed(object? sender, EventArgs e)
    {
        if (sender is ArtifactWidgetWindow widget)
        {
            widget.Closed -= OnWidgetWindowClosed;
            widget.BridgeCommandReceived -= OnWidgetBridgeCommandReceived;
            if (widget.Handle != IntPtr.Zero)
            {
                _openWidgetHandles.TryRemove(widget.Handle, out _);
            }

            if (_openWidgets.Remove(widget))
            {
                if (_openWidgets.Count == 0)
                {
                    _anchorTracker.UntrackOwner(AnchorOwnerKey);
                }

                NotifyCountChanged();
            }
        }
    }

    private void OnAnchoredWindowPositionChanged(IntPtr hwnd, int deltaPxX, int deltaPxY, bool hidden)
    {
        _dispatcher.InvokeAsync(() =>
        {
            foreach (var widget in _openWidgets)
            {
                if (widget.IsAnchored && widget.AnchorWindowHandle == hwnd)
                {
                    widget.ApplyAnchorTranslation(deltaPxX, deltaPxY, hidden);
                }
            }
        });
    }

    private void OnAnchoredWindowClosed(IntPtr hwnd)
    {
        _dispatcher.InvokeAsync(() =>
        {
            var anchored = _openWidgets.Where(w => w.IsAnchored && w.AnchorWindowHandle == hwnd).ToList();
            foreach (var w in anchored)
            {
                _openWidgets.Remove(w);
                w.Closed -= OnWidgetWindowClosed;
                w.BridgeCommandReceived -= OnWidgetBridgeCommandReceived;
                if (w.Handle != IntPtr.Zero)
                {
                    _openWidgetHandles.TryRemove(w.Handle, out _);
                }
                w.Close();
            }

            if (_openWidgets.Count == 0)
            {
                _anchorTracker.UntrackOwner(AnchorOwnerKey);
            }

            if (anchored.Count > 0)
            {
                NotifyCountChanged();
            }
        });
    }

    /// <summary>
    /// Must only be invoked on the WPF STA UI thread so CoreWebView2Environment shares the exact
    /// apartment with ArtifactWebView.EnsureCoreWebView2Async.
    /// </summary>
    private Task<CoreWebView2Environment> GetOrCreateEnvironmentOnUiThreadAsync()
    {
        _dispatcher.VerifyAccess();

        if (_envInitTask is not null && !_envInitTask.IsFaulted && !_envInitTask.IsCanceled)
        {
            return _envInitTask;
        }

        _envInitTask = CreateEnvironmentOnUiThreadAsync();
        return _envInitTask;
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentOnUiThreadAsync()
    {
        string rootDir = GetProfileRootDirectory();
        string userDataDir = Path.Combine(rootDir, $"p{Environment.ProcessId}");
        Directory.CreateDirectory(userDataDir);

        return await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataDir,
            options: new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-sync"));
    }

    private static string GetProfileRootDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Navigator",
            "WebView2");

    private static void CleanupStaleProcessProfiles(string rootDir)
    {
        try
        {
            if (!Directory.Exists(rootDir))
            {
                return;
            }

            int selfPid = Environment.ProcessId;
            foreach (string dir in Directory.EnumerateDirectories(rootDir, "p*"))
            {
                string name = Path.GetFileName(dir);
                if (name.Length < 2 || !int.TryParse(name.AsSpan(1), out int pid) || pid == selfPid)
                {
                    continue;
                }

                bool alive = false;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    alive = !p.HasExited;
                }
                catch
                {
                    alive = false;
                }

                if (!alive)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                    catch
                    {
                        // Ignore locked or already-removed directories.
                    }
                }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static (double X, double Y) GetDpiScale(Visual visual)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(visual);
            return (Math.Max(0.5, dpi.DpiScaleX), Math.Max(0.5, dpi.DpiScaleY));
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    private static bool CheckWebView2RuntimeAvailable()
    {
        try
        {
            string version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return !string.IsNullOrWhiteSpace(version);
        }
        catch
        {
            return false;
        }
    }

    private void NotifyCountChanged() =>
        ActiveArtifactCountChanged?.Invoke(_openWidgets.Count);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CloseArtifacts();
        _disposed = true;
        _anchorTracker.WindowPositionChanged -= OnAnchoredWindowPositionChanged;
        _anchorTracker.WindowClosed -= OnAnchoredWindowClosed;
        _anchorTracker.UntrackOwner(AnchorOwnerKey);
        if (_ownsAnchorTracker)
        {
            _anchorTracker.Dispose();
        }
    }
}
