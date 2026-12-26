using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using SkydiveWin.Interop;
using SkydiveWin.Services;

namespace SkydiveWin;

/// <summary>
/// Borderless, capture-excluded floating WebView2 host for Phase 4 onscreen interactive artifacts.
/// Locks down WebView2 at both the Chromium iframe sandbox layer and native CoreWebView2 event layer.
/// </summary>
public partial class ArtifactWidgetWindow : Window
{
    private readonly string? _vendorDir;
    private readonly WidgetBridgePolicy _bridgePolicy = new();
    private string _rawModelHtml = string.Empty;
    private string _widgetTitle;
    private IntPtr _hwnd;
    private bool _webViewInitialized;
    private bool _isClosing;
    private bool _isProgrammaticMove;
    private bool _hasRenderedOnce;
    private bool _isAnchored;
    private bool _isHiddenByAnchor;
    private bool _isHiddenForEvasion;
    private bool _expectingShellNavigate;
    private TaskCompletionSource<bool>? _navigationTcs;

    public string WidgetId { get; }
    public string WidgetTitle => _widgetTitle;
    public IntPtr Handle => _hwnd;
    public IntPtr AnchorWindowHandle { get; private set; }
    public int BaselineDeltaPhysicalX { get; private set; }
    public int BaselineDeltaPhysicalY { get; private set; }
    public double AnchorBaseLeftDip { get; private set; }
    public double AnchorBaseTopDip { get; private set; }
    public bool IsAnchored => _isAnchored && AnchorWindowHandle != IntPtr.Zero;
    public bool IsHiddenByAnchor => _isHiddenByAnchor;
    public bool UserExplicitlyDetached { get; private set; }
    public bool IsClosingOrClosed => _isClosing;

    public event Action<ArtifactWidgetWindow>? UserDetachedAnchor;
    public event Action<ArtifactWidgetWindow, ParsedBridgeCommand>? BridgeCommandReceived;

    public ArtifactWidgetWindow(string widgetId, string title)
    {
        WidgetId = widgetId;
        _widgetTitle = title;
        _vendorDir = ArtifactHtmlSandbox.ResolveVendorDirectory();
        InitializeComponent();

        ArtifactWebView.AllowExternalDrop = false;
        WidgetTitleText.Text = title;
        Title = $"Navigator · {title}";
        ContentRendered += (_, _) => _hasRenderedOnce = true;
        LocationChanged += OnLocationChanged;
        Closing += OnClosing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Strip WS_MAXIMIZEBOX so double-clicking the caption bar never triggers maximized frame overhang.
        long style = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~NativeMethods.WS_MAXIMIZEBOX;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        // Hide from Alt+Tab and exclude from screen captures so Navigator screenshots stay unobstructed.
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

        try
        {
            int darkMode = 1;
            NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            int cornerPref = NativeMethods.DWMWCP_ROUND;
            NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            // Subtle cool slate-blue border (#3B5374 in COLORREF BGR = 0x0074533B)
            int borderColor = 0x0074533B;
            NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch
        {
            // Ignore DWM styling on older Windows builds.
        }
    }

    public void SetAnchorState(IntPtr anchorHwnd, int baselineDx, int baselineDy)
    {
        AnchorWindowHandle = anchorHwnd;
        BaselineDeltaPhysicalX = baselineDx;
        BaselineDeltaPhysicalY = baselineDy;
        AnchorBaseLeftDip = Left;
        AnchorBaseTopDip = Top;
        _isAnchored = anchorHwnd != IntPtr.Zero;
        if (_isAnchored)
        {
            UserExplicitlyDetached = false;
        }
        UpdatePinVisual();
    }

    public void DetachAnchor(bool byUser = false)
    {
        _isAnchored = false;
        AnchorWindowHandle = IntPtr.Zero;
        if (byUser)
        {
            UserExplicitlyDetached = true;
        }
        UpdatePinVisual();
    }

    public void HideForEvasion()
    {
        if (_isClosing)
        {
            return;
        }

        _isHiddenForEvasion = true;
        if (IsVisible)
        {
            Hide();
        }
    }

    public void RestoreFromEvasion()
    {
        _isHiddenForEvasion = false;
        if (!_isClosing && !_isHiddenByAnchor && !IsVisible)
        {
            ShowProgrammatically();
        }
    }

    public void ShowProgrammatically()
    {
        if (_isClosing)
        {
            return;
        }

        _isProgrammaticMove = true;
        try
        {
            Show();
        }
        finally
        {
            _isProgrammaticMove = false;
        }
    }

    public void ApplyProgrammaticPlacement(double leftDip, double topDip, double? widthDip = null, double? heightDip = null)
    {
        _isProgrammaticMove = true;
        try
        {
            if (_hwnd != IntPtr.Zero && IsVisible)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                int physLeft = (int)Math.Round(leftDip * Math.Max(0.5, dpi.DpiScaleX));
                int physTop = (int)Math.Round(topDip * Math.Max(0.5, dpi.DpiScaleY));
                uint flags = NativeMethods.SWP_NOACTIVATE;
                int physW = 0;
                int physH = 0;
                if (widthDip.HasValue && heightDip.HasValue)
                {
                    physW = (int)Math.Round(widthDip.Value * Math.Max(0.5, dpi.DpiScaleX));
                    physH = (int)Math.Round(heightDip.Value * Math.Max(0.5, dpi.DpiScaleY));
                }
                else
                {
                    flags |= NativeMethods.SWP_NOSIZE;
                }

                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_TOPMOST,
                    physLeft,
                    physTop,
                    physW,
                    physH,
                    flags);
            }
            else
            {
                Left = leftDip;
                Top = topDip;
                if (widthDip.HasValue)
                {
                    Width = widthDip.Value;
                }
                if (heightDip.HasValue)
                {
                    Height = heightDip.Value;
                }
            }
        }
        finally
        {
            _isProgrammaticMove = false;
        }
    }

    public void ApplyAnchorTranslation(int currentWindowDeltaPxX, int currentWindowDeltaPxY, bool hiddenByAnchor)
    {
        if (!IsAnchored || _isClosing)
        {
            return;
        }

        _isHiddenByAnchor = hiddenByAnchor;
        if (hiddenByAnchor)
        {
            if (IsVisible)
            {
                Hide();
            }
            SetMemoryTarget(low: true);
            return;
        }

        SetMemoryTarget(low: false);
        var dpi = VisualTreeHelper.GetDpi(this);
        var (itemPxDx, itemPxDy) = WindowAnchorTracker.ComputeItemTranslation(
            currentWindowDeltaPxX,
            currentWindowDeltaPxY,
            BaselineDeltaPhysicalX,
            BaselineDeltaPhysicalY);

        double targetLeft = AnchorBaseLeftDip + itemPxDx / Math.Max(0.5, dpi.DpiScaleX);
        double targetTop = AnchorBaseTopDip + itemPxDy / Math.Max(0.5, dpi.DpiScaleY);

        ApplyProgrammaticPlacement(targetLeft, targetTop);
        if (!IsVisible && !_isHiddenForEvasion)
        {
            ShowProgrammatically();
        }
    }

    public void UpdateTitle(string title)
    {
        _widgetTitle = title;
        WidgetTitleText.Text = title;
        Title = $"Navigator · {title}";
    }

    public async Task<IReadOnlyList<string>> RenderSandboxedHtmlAsync(
        CoreWebView2Environment environment,
        string rawModelHtml,
        CancellationToken ct)
    {
        if (_isClosing)
        {
            return Array.Empty<string>();
        }

        if (!_webViewInitialized)
        {
            await ArtifactWebView.EnsureCoreWebView2Async(environment);
            if (_isClosing || ArtifactWebView.CoreWebView2 is null)
            {
                return Array.Empty<string>();
            }

            await ConfigureStrictSandboxAsync(ArtifactWebView.CoreWebView2);
            _webViewInitialized = true;
        }

        var core = ArtifactWebView.CoreWebView2;
        if (core is null || _isClosing)
        {
            return Array.Empty<string>();
        }

        _rawModelHtml = rawModelHtml;

        // Collapse WebView2 during load so LoadingOverlay is not hidden behind Win32 airspace on re-renders.
        ArtifactWebView.Visibility = Visibility.Collapsed;
        CrashOverlay.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Visible;

        _navigationTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hasVendor = !string.IsNullOrWhiteSpace(_vendorDir) && Directory.Exists(_vendorDir);
        string shellHtml = ArtifactHtmlSandbox.BuildOuterShellHtml(rawModelHtml, includeVendorAssets: hasVendor);
        _expectingShellNavigate = true;
        core.NavigateToString(shellHtml);

        bool navCompleted = false;
        bool navSucceeded = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
        try
        {
            navSucceeded = await _navigationTcs.Task.WaitAsync(timeoutCts.Token);
            navCompleted = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            navCompleted = false;
        }
        finally
        {
            _expectingShellNavigate = false;
        }

        if (_isClosing)
        {
            return Array.Empty<string>();
        }

        LoadingOverlay.Visibility = Visibility.Collapsed;
        ArtifactWebView.Visibility = Visibility.Visible;

        if (!navCompleted || !navSucceeded)
        {
            return new[] { !navCompleted
                ? "Interactive view shell load timed out before completing."
                : "Interactive view shell navigation failed or was blocked." };
        }

        // Give inline iframe scripts a brief moment to execute initial render & surface any immediate errors.
        await Task.Delay(140, ct);
        return await CollectRuntimeErrorsAsync();
    }

    public (int Left, int Top, int Width, int Height) GetPhysicalBounds()
    {
        if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return (rect.Left, rect.Top, rect.Width, rect.Height);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        return (
            (int)Math.Round(Left * dpi.DpiScaleX),
            (int)Math.Round(Top * dpi.DpiScaleY),
            (int)Math.Round(ActualWidth * dpi.DpiScaleX),
            (int)Math.Round(ActualHeight * dpi.DpiScaleY));
    }

    private async Task ConfigureStrictSandboxAsync(CoreWebView2 core)
    {
        var s = core.Settings;
        s.IsScriptEnabled = true;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.IsStatusBarEnabled = false;
        s.AreHostObjectsAllowed = false;
        // Enable WebMessage ONLY on the top-level trusted outer shell (sandboxed opaque-origin srcdoc iframe
        // cannot access window.chrome.webview directly and must pass the outer shell's ev.source + userActivation gate).
        s.IsWebMessageEnabled = true;
        s.AreDefaultScriptDialogsEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsBuiltInErrorPageEnabled = false;
        s.IsReputationCheckingRequired = false;

        // Map bundled offline vendor directory (KaTeX + NavChart) with Allow so CORS WOFF2 font
        // fetches from the opaque-origin srcdoc iframe succeed without any internet access.
        if (!string.IsNullOrWhiteSpace(_vendorDir) && Directory.Exists(_vendorDir))
        {
            core.SetVirtualHostNameToFolderMapping(
                ArtifactHtmlSandbox.VendorHost,
                _vendorDir,
                CoreWebView2HostResourceAccessKind.Allow);
        }

        // Install WebRTC + diagnostic guard before any script executes in any frame/document.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(ArtifactHtmlSandbox.DocumentCreatedGuardScript);

        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!ArtifactHtmlSandbox.IsAllowedResourceUri(args.Request.Uri))
            {
                args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked by Navigator Sandbox", string.Empty);
            }
        };

        core.NavigationStarting += (_, args) =>
        {
            // Allow trusted host NavigateToString() top-level load (which WebView2 reports as about:blank
            // or data:text/html depending on runtime version), while blocking all other top-level navigations.
            bool isHostShellLoad = _expectingShellNavigate
                && (ArtifactHtmlSandbox.IsAllowedNavigationUri(args.Uri)
                    || (!string.IsNullOrWhiteSpace(args.Uri)
                        && args.Uri.Trim().StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)));
            if (isHostShellLoad)
            {
                _expectingShellNavigate = false;
                return;
            }

            if (!ArtifactHtmlSandbox.IsAllowedNavigationUri(args.Uri))
            {
                args.Cancel = true;
            }
        };

        core.FrameNavigationStarting += (_, args) =>
        {
            if (!ArtifactHtmlSandbox.IsAllowedNavigationUri(args.Uri))
            {
                args.Cancel = true;
            }
        };

        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.ScriptDialogOpening += (_, args) =>
        {
            // Never allow native modal popups; AreDefaultScriptDialogsEnabled=false already suppresses them.
            _ = args.Kind;
        };

        core.NavigationCompleted += (_, args) =>
        {
            _navigationTcs?.TrySetResult(args.IsSuccess);
        };

        // Subscribe ONLY to top-level CoreWebView2.WebMessageReceived (never CoreWebView2Frame.WebMessageReceived).
        core.WebMessageReceived += (_, args) =>
        {
            if (_isClosing)
            {
                return;
            }

            // Defense-in-depth: accept messages only from the top-level shell document's current source.
            if (!string.Equals(args.Source, core.Source, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string? rawJson;
            try
            {
                rawJson = args.TryGetWebMessageAsString();
            }
            catch
            {
                return;
            }

            if (!_bridgePolicy.TryConsumeRateLimit(DateTimeOffset.UtcNow))
            {
                return;
            }

            var parsed = WidgetBridgePolicy.ValidateAndParse(rawJson);
            if (parsed.Kind != WidgetBridgeActionKind.Invalid)
            {
                // Dispatch off the synchronous WebView2 WebMessageReceived callback so confirmation dialogs
                // never create a nested Win32 message loop inside a WebView2 COM event handler.
                Dispatcher.InvokeAsync(() => BridgeCommandReceived?.Invoke(this, parsed));
            }
        };

        core.ProcessFailed += (_, _) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isClosing)
                {
                    // Collapse the Win32 WebView2 child HWND so WPF CrashOverlay is never hidden by airspace.
                    ArtifactWebView.Visibility = Visibility.Collapsed;
                    LoadingOverlay.Visibility = Visibility.Collapsed;
                    CrashOverlay.Visibility = Visibility.Visible;
                }
            });
        };
    }

    private async Task<IReadOnlyList<string>> CollectRuntimeErrorsAsync()
    {
        if (_isClosing || ArtifactWebView.CoreWebView2 is null)
        {
            return Array.Empty<string>();
        }

        try
        {
            string rawJson = await ArtifactWebView.CoreWebView2.ExecuteScriptAsync("JSON.stringify(window.__navErrors || [])");
            if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "null")
            {
                return Array.Empty<string>();
            }

            // ExecuteScriptAsync returns a JSON-encoded string literal; unwrap once then deserialize array.
            string? unwrapped = JsonSerializer.Deserialize<string>(rawJson);
            if (string.IsNullOrWhiteSpace(unwrapped))
            {
                return Array.Empty<string>();
            }

            var list = JsonSerializer.Deserialize<List<string>>(unwrapped);
            return list is { Count: > 0 } ? list : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private void SetMemoryTarget(bool low)
    {
        try
        {
            if (_webViewInitialized && !_isClosing && ArtifactWebView.CoreWebView2 is not null)
            {
                ArtifactWebView.CoreWebView2.MemoryUsageTargetLevel = low
                    ? CoreWebView2MemoryUsageTargetLevel.Low
                    : CoreWebView2MemoryUsageTargetLevel.Normal;
            }
        }
        catch
        {
            // Best-effort memory hint.
        }
    }

    private void UpdatePinVisual()
    {
        PinToggleButton.Opacity = _isAnchored ? 1.0 : 0.45;
        PinToggleButton.ToolTip = _isAnchored
            ? "Anchored to window — click to detach"
            : "Detached (stays in place)";
    }

    private void OnLocationChanged(object? sender, EventArgs e)
    {
        if (!_hasRenderedOnce || _isProgrammaticMove || !_isAnchored || !IsVisible)
        {
            return;
        }

        DetachAnchor(byUser: true);
        UserDetachedAnchor?.Invoke(this);
    }

    private void PinToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isAnchored)
        {
            DetachAnchor(byUser: true);
            UserDetachedAnchor?.Invoke(this);
        }
    }

    private async void SaveWidgetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing || string.IsNullOrWhiteSpace(_rawModelHtml))
        {
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save Interactive View as Standalone HTML",
            Filter = "HTML Document (*.html)|*.html",
            DefaultExt = ".html",
            FileName = ArtifactHtmlSandbox.SanitizeExportFileName(_widgetTitle)
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string exportHtml = ArtifactHtmlSandbox.BuildStandaloneExportHtml(_widgetTitle, _rawModelHtml, _vendorDir);
            File.WriteAllText(dlg.FileName, exportHtml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            SaveWidgetButton.Content = "✓";
            SaveWidgetButton.ToolTip = $"Saved to {Path.GetFileName(dlg.FileName)}";
            await Task.Delay(1800);
            if (!_isClosing)
            {
                SaveWidgetButton.Content = "⬇";
                SaveWidgetButton.ToolTip = "Save as standalone HTML";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save HTML file: {ex.Message}", "Navigator", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseWidgetButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        _navigationTcs?.TrySetCanceled();
        try
        {
            ArtifactWebView.Dispose();
        }
        catch
        {
            // Ignore disposal errors if closed mid-initialization.
        }
    }
}
