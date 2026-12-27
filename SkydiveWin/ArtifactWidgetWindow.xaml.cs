using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using SkydiveWin.Interop;
using SkydiveWin.Services;

namespace SkydiveWin;

/// <summary>
/// Chromeless, paper-adaptive, capture-excluded floating WebView2CompositionControl host for onscreen
/// interactive artifacts. Supports seamless page-integrated Margin mode, frosted Floating cards, and
/// compact framed Window mode while preserving strict Chromium iframe + CoreWebView2 sandboxing.
/// </summary>
public partial class ArtifactWidgetWindow : Window
{
    private readonly string? _vendorDir;
    private readonly WidgetBridgePolicy _bridgePolicy = new();
    private readonly DispatcherTimer _hoverFadeTimer;
    private string _rawModelHtml = string.Empty;
    private string _widgetTitle;
    private ArtifactAppearance _appearance = ArtifactAppearance.Margin;
    private bool _isLightTheme;
    private byte? _sampledBgR;
    private byte? _sampledBgG;
    private byte? _sampledBgB;
    private IntPtr _hwnd;
    private bool _webViewInitialized;
    private bool _isClosing;
    private bool _isProgrammaticMove;
    private bool _hasRenderedOnce;
    private bool _isAnchored;
    private bool _isHiddenByAnchor;
    private bool _isHiddenForEvasion;
    private bool _expectingShellNavigate;
    private bool _isHoverChromeVisible;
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
    public ArtifactAppearance Appearance => _appearance;
    public bool IsLightTheme => _isLightTheme;

    public event Action<ArtifactWidgetWindow>? UserDetachedAnchor;
    public event Action<ArtifactWidgetWindow, ParsedBridgeCommand>? BridgeCommandReceived;

    public ArtifactWidgetWindow(string widgetId, string title)
    {
        WidgetId = widgetId;
        _widgetTitle = title;
        _vendorDir = ArtifactHtmlSandbox.ResolveVendorDirectory();
        InitializeComponent();

        ArtifactWebView.AllowExternalDrop = false;
        ArtifactWebView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        WidgetTitleText.Text = title;
        HoverTitleText.Text = title;
        Title = $"Navigator · {title}";

        _hoverFadeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(320)
        };
        _hoverFadeTimer.Tick += (_, _) =>
        {
            _hoverFadeTimer.Stop();
            if (!IsMouseOver && !_isClosing)
            {
                SetHoverChromeVisible(false);
            }
        };

        MouseEnter += (_, _) => OnPointerEnteredWidget();
        PreviewMouseMove += (_, _) => OnPointerEnteredWidget();
        MouseLeave += (_, _) => OnPointerLeftWidget();
        ContentRendered += (_, _) => _hasRenderedOnce = true;
        LocationChanged += OnLocationChanged;
        Closing += OnClosing;

        ApplyVisualStyle(ArtifactAppearance.Margin, isLightTheme: false, null, null, null);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // Strip WS_MAXIMIZEBOX so nothing can accidentally maximize a floating overlay.
        long style = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~NativeMethods.WS_MAXIMIZEBOX;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        // Hide from Alt+Tab and exclude from screen captures so Navigator screenshots stay unobstructed.
        long exStyle = NativeMethods.GetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtrSafe(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void ApplyVisualStyle(
        ArtifactAppearance appearance,
        bool isLightTheme,
        byte? sampledBgR,
        byte? sampledBgG,
        byte? sampledBgB)
    {
        _appearance = appearance;
        _isLightTheme = isLightTheme;
        _sampledBgR = sampledBgR;
        _sampledBgG = sampledBgG;
        _sampledBgB = sampledBgB;

        bool isWindowChrome = appearance == ArtifactAppearance.Window;
        ChromeRow.Height = new GridLength(isWindowChrome ? 30 : 28);
        WindowHeaderBar.Visibility = isWindowChrome ? Visibility.Visible : Visibility.Collapsed;
        HoverChromeHost.Visibility = isWindowChrome ? Visibility.Collapsed : Visibility.Visible;

        if (isWindowChrome)
        {
            _hoverFadeTimer.Stop();
            _isHoverChromeVisible = false;
            HoverBridgeStrip.Visibility = Visibility.Collapsed;
            HoverPill.Opacity = 0;
            HoverPill.IsHitTestVisible = false;
        }

        // Theme hover pill & header controls for high contrast on both light paper and dark glass.
        if (isLightTheme)
        {
            HoverPill.Background = new SolidColorBrush(Color.FromArgb(0xEC, 0xFF, 0xFF, 0xFF));
            HoverPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0x0F, 0x17, 0x2A));
            HoverPill.Effect = new DropShadowEffect { Color = Color.FromRgb(0x0F, 0x17, 0x2A), BlurRadius = 10, ShadowDepth = 2, Opacity = 0.14 };
            HoverGripGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            HoverTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            HoverSaveButton.Foreground = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            HoverPinButton.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            HoverCloseButton.Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));

            WindowHeaderBar.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xF8, 0xFA, 0xFC));
            WindowHeaderBar.BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0x0F, 0x17, 0x2A));
            HeaderDot.Fill = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            WidgetTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            SaveWidgetButton.Foreground = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            PinToggleButton.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            CloseWidgetButton.Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
            LoadingText.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
        }
        else
        {
            HoverPill.Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x0F, 0x17, 0x2A));
            HoverPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x38, 0xBD, 0xF8));
            HoverPill.Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 12, ShadowDepth = 2, Opacity = 0.42 };
            HoverGripGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            HoverTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            HoverSaveButton.Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
            HoverPinButton.Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
            HoverCloseButton.Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));

            WindowHeaderBar.Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x10, 0x1A, 0x2E));
            WindowHeaderBar.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x53, 0x74));
            HeaderDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE));
            WidgetTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            SaveWidgetButton.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));
            PinToggleButton.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            CloseWidgetButton.Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
            LoadingText.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        }

        // Apply appearance surface: Margin melts seamlessly into sampled page color; Floating uses frosted glass; Window uses framed panel.
        switch (appearance)
        {
            case ArtifactAppearance.Margin:
            {
                byte r = sampledBgR ?? (byte)(isLightTheme ? 0xFF : 0x0E);
                byte g = sampledBgG ?? (byte)(isLightTheme ? 0xFF : 0x16);
                byte b = sampledBgB ?? (byte)(isLightTheme ? 0xFF : 0x28);
                ContentBorder.Background = new SolidColorBrush(Color.FromArgb(0xDC, r, g, b));
                ContentBorder.CornerRadius = new CornerRadius(10);
                ContentBorder.BorderThickness = new Thickness(1);
                ContentBorder.BorderBrush = _isHoverChromeVisible ? GetHoverOutlineBrush() : Brushes.Transparent;
                ContentBorder.Effect = null;
                break;
            }

            case ArtifactAppearance.Floating:
            {
                ContentBorder.Background = isLightTheme
                    ? new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0xE8, 0x0F, 0x17, 0x2A));
                ContentBorder.CornerRadius = new CornerRadius(14);
                ContentBorder.BorderThickness = new Thickness(1);
                ContentBorder.BorderBrush = isLightTheme
                    ? new SolidColorBrush(Color.FromArgb(0x28, 0x0F, 0x17, 0x2A))
                    : new SolidColorBrush(Color.FromArgb(0x48, 0x38, 0xBD, 0xF8));
                ContentBorder.Effect = new DropShadowEffect
                {
                    Color = isLightTheme ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black,
                    BlurRadius = 18,
                    ShadowDepth = 4,
                    Opacity = isLightTheme ? 0.16 : 0.42
                };
                break;
            }

            default: // ArtifactAppearance.Window
            {
                ContentBorder.Background = isLightTheme
                    ? new SolidColorBrush(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0xF5, 0x0B, 0x12, 0x20));
                ContentBorder.CornerRadius = new CornerRadius(0, 0, 12, 12);
                ContentBorder.BorderThickness = new Thickness(1);
                ContentBorder.BorderBrush = isLightTheme
                    ? new SolidColorBrush(Color.FromArgb(0x30, 0x0F, 0x17, 0x2A))
                    : new SolidColorBrush(Color.FromRgb(0x3B, 0x53, 0x74));
                ContentBorder.Effect = new DropShadowEffect
                {
                    Color = isLightTheme ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.Black,
                    BlurRadius = 18,
                    ShadowDepth = 5,
                    Opacity = isLightTheme ? 0.18 : 0.46
                };
                break;
            }
        }
    }

    private Brush GetHoverOutlineBrush() =>
        _isLightTheme
            ? new SolidColorBrush(Color.FromArgb(0x44, 0x02, 0x84, 0xC7))
            : new SolidColorBrush(Color.FromArgb(0x55, 0x38, 0xBD, 0xF8));

    private void OnPointerEnteredWidget()
    {
        if (_isClosing || _appearance == ArtifactAppearance.Window)
        {
            return;
        }

        _hoverFadeTimer.Stop();
        SetHoverChromeVisible(true);
    }

    private void OnPointerLeftWidget()
    {
        if (_isClosing || _appearance == ArtifactAppearance.Window)
        {
            return;
        }

        _hoverFadeTimer.Stop();
        _hoverFadeTimer.Start();
    }

    private void SetHoverChromeVisible(bool visible)
    {
        if (_isHoverChromeVisible == visible)
        {
            return;
        }

        _isHoverChromeVisible = visible;
        HoverPill.IsHitTestVisible = visible;
        HoverBridgeStrip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        var anim = new DoubleAnimation(visible ? 0.96 : 0.0, TimeSpan.FromMilliseconds(visible ? 130 : 210))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        HoverPill.BeginAnimation(OpacityProperty, anim);

        if (_appearance == ArtifactAppearance.Margin)
        {
            ContentBorder.BorderBrush = visible ? GetHoverOutlineBrush() : Brushes.Transparent;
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
        HoverTitleText.Text = title;
        Title = $"Navigator · {title}";
    }

    public async Task<IReadOnlyList<string>> RenderSandboxedHtmlAsync(
        CoreWebView2Environment environment,
        string rawModelHtml,
        bool isLightTheme,
        bool transparentBackground,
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

            ArtifactWebView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            await ConfigureStrictSandboxAsync(ArtifactWebView.CoreWebView2);
            _webViewInitialized = true;
        }

        var core = ArtifactWebView.CoreWebView2;
        if (core is null || _isClosing)
        {
            return Array.Empty<string>();
        }

        _rawModelHtml = rawModelHtml;

        CrashOverlay.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Visible;

        _navigationTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hasVendor = !string.IsNullOrWhiteSpace(_vendorDir) && Directory.Exists(_vendorDir);
        string shellHtml = ArtifactHtmlSandbox.BuildOuterShellHtml(
            rawModelHtml,
            includeVendorAssets: hasVendor,
            isLightTheme: isLightTheme,
            transparentBackground: transparentBackground);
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
                Dispatcher.InvokeAsync(() => BridgeCommandReceived?.Invoke(this, parsed));
            }
        };

        core.ProcessFailed += (_, _) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isClosing)
                {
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
        double opacity = _isAnchored ? 1.0 : 0.45;
        string tip = _isAnchored
            ? "Anchored to window — click to detach"
            : "Detached (stays in place)";
        PinToggleButton.Opacity = opacity;
        PinToggleButton.ToolTip = tip;
        HoverPinButton.Opacity = opacity;
        HoverPinButton.ToolTip = tip;
    }

    private void DragStrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !_isClosing)
        {
            try
            {
                DragMove();
            }
            catch
            {
                // Ignore if mouse button released before DragMove entered modal loop.
            }
        }
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, ArtifactHtmlSandbox.MaxWidthDip);
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double nextW = Math.Clamp(Width - e.HorizontalChange, MinWidth, ArtifactHtmlSandbox.MaxWidthDip);
        double appliedDelta = Width - nextW;
        if (Math.Abs(appliedDelta) > 0.1)
        {
            Left += appliedDelta;
            Width = nextW;
        }
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, ArtifactHtmlSandbox.MaxHeightDip);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, ArtifactHtmlSandbox.MaxWidthDip);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, ArtifactHtmlSandbox.MaxHeightDip);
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
            string exportHtml = ArtifactHtmlSandbox.BuildStandaloneExportHtml(_widgetTitle, _rawModelHtml, _vendorDir, _isLightTheme);
            File.WriteAllText(dlg.FileName, exportHtml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            SaveWidgetButton.Content = "✓";
            HoverSaveButton.Content = "✓";
            string savedTip = $"Saved to {Path.GetFileName(dlg.FileName)}";
            SaveWidgetButton.ToolTip = savedTip;
            HoverSaveButton.ToolTip = savedTip;
            await Task.Delay(1800);
            if (!_isClosing)
            {
                SaveWidgetButton.Content = "⬇";
                HoverSaveButton.Content = "⬇";
                SaveWidgetButton.ToolTip = "Save as standalone HTML";
                HoverSaveButton.ToolTip = "Save as standalone HTML";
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
        _hoverFadeTimer.Stop();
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
