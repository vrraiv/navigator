using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SkydiveWin.Services;

/// <summary>
/// Pure, unit-testable HTML sandbox builder, offline vendor-asset export packager, and smart placement
/// geometry for onscreen interactive artifacts. Wraps model-generated HTML inside a locked-down iframe
/// (sandbox="allow-scripts") with strict CSP, WebRTC blocking, bundled offline KaTeX/NavChart support,
/// dark-mode defaults, and inline runtime/CSP error reporting.
/// </summary>
public static class ArtifactHtmlSandbox
{
    public const string VendorHost = "navigator.local";
    public const string VendorOrigin = "https://navigator.local";
    public const int MaxHtmlBytes = 32_768;
    public const int MinWidthDip = 260;
    public const int MaxWidthDip = 920;
    public const int MinHeightDip = 180;
    public const int MaxHeightDip = 780;
    public const int DefaultWidthDip = 480;
    public const int DefaultHeightDip = 440;
    public const int BottomSafeReserveDip = 96; // Reserves space for AnnotationDismissBar on auto placement
    public const int ExplicitBottomSafeReserveDip = 64; // Compact bottom dismiss strip clearance on explicit (x, y) placement
    public const int ApprovalSafeWidthDip = 480; // Reserves bottom-right rectangle for ApprovalWindow on auto placement
    public const int ApprovalSafeHeightDip = 360;

    public const string StrictCsp =
        "default-src 'none'; script-src 'unsafe-inline' https://navigator.local; style-src 'unsafe-inline' https://navigator.local; " +
        "img-src data: blob:; media-src data: blob:; font-src data: https://navigator.local; " +
        "connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; webrtc 'block';";

    public const string StandaloneExportCsp =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
        "img-src data: blob:; media-src data: blob:; font-src data:; " +
        "connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; webrtc 'block';";

    public const string OuterShellCsp =
        "default-src 'none'; script-src 'unsafe-inline' https://navigator.local; style-src 'unsafe-inline' https://navigator.local; " +
        "font-src data: https://navigator.local; img-src data: blob:; media-src data: blob:; " +
        "frame-src 'self' about:; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; webrtc 'block';";

    public const string StandaloneWebRtcGuardScript = """
        (function () {
          try {
            ['RTCPeerConnection', 'webkitRTCPeerConnection', 'mozRTCPeerConnection'].forEach(function (k) {
              if (k in window) {
                Object.defineProperty(window, k, { value: undefined, configurable: false, writable: false });
              }
            });
            Object.defineProperty(window, 'NavigatorBridge', {
              value: Object.freeze({ copyText: function () { return false; }, pulseHighlight: function () { return false; } }),
              configurable: false,
              writable: false
            });
          } catch (_) {}
        })();
        """;

    /// <summary>
    /// Idempotent WebRTC + runtime/CSP diagnostic guard installed via WebView2's
    /// AddScriptToExecuteOnDocumentCreatedAsync (so it executes before any document script in every frame)
    /// and also embedded inside the inner srcdoc document as defense-in-depth.
    /// </summary>
    public const string DocumentCreatedGuardScript = """
        (function () {
          if (window.__navGuardInstalled) return;
          window.__navGuardInstalled = true;
          try {
            ['RTCPeerConnection', 'webkitRTCPeerConnection', 'mozRTCPeerConnection'].forEach(function (k) {
              if (k in window) {
                Object.defineProperty(window, k, { value: undefined, configurable: false, writable: false });
              }
            });
          } catch (_) {}
          if (window.parent && window.parent !== window) {
            function report(msg) {
              try { window.parent.postMessage({ __navDiag: true, msg: String(msg) }, '*'); } catch (_) {}
            }
            window.addEventListener('error', function (e) {
              report('JS error: ' + (e && e.message ? e.message : 'unknown') + (e && e.lineno ? ' (line ' + e.lineno + ')' : ''));
            });
            window.addEventListener('unhandledrejection', function (e) {
              report('Unhandled rejection: ' + (e && e.reason ? (e.reason.message || e.reason) : 'unknown'));
            });
            document.addEventListener('securitypolicyviolation', function (e) {
              report('Blocked by sandbox CSP (' + (e.violatedDirective || 'policy') + '): ' + (e.blockedURI || 'inline'));
            });
            try {
              var bridge = Object.freeze({
                copyText: function (text) {
                  if (!navigator.userActivation || !navigator.userActivation.isActive) return false;
                  if (typeof text !== 'string' || !text.length) return false;
                  window.parent.postMessage({ __navBridge: true, action: 'copyText', text: text.slice(0, 17000) }, '*');
                  return true;
                },
                pulseHighlight: function (opts) {
                  if (!navigator.userActivation || !navigator.userActivation.isActive) return false;
                  if (!opts || typeof opts !== 'object') return false;
                  window.parent.postMessage({
                    __navBridge: true,
                    action: 'pulseHighlight',
                    x: Number(opts.x),
                    y: Number(opts.y),
                    width: opts.width !== undefined ? Number(opts.width) : undefined,
                    height: opts.height !== undefined ? Number(opts.height) : undefined,
                    label: typeof opts.label === 'string' ? opts.label.slice(0, 80) : undefined,
                    color: typeof opts.color === 'string' ? opts.color.slice(0, 20) : undefined
                  }, '*');
                  return true;
                }
              });
              Object.defineProperty(window, 'NavigatorBridge', { value: bridge, configurable: false, writable: false });
            } catch (_) {}
          }
        })();
        """;

    private static readonly Regex SlugInvalidChars = new(@"[^a-z0-9\-_]+", RegexOptions.Compiled);

    public static string NormalizeId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return "widget-" + Guid.NewGuid().ToString("N")[..8];
        }

        string lower = rawId.Trim().ToLowerInvariant();
        string slug = SlugInvalidChars.Replace(lower, "-").Trim('-');
        if (slug.Length > 40)
        {
            slug = slug[..40].TrimEnd('-');
        }

        return string.IsNullOrWhiteSpace(slug)
            ? "widget-" + Guid.NewGuid().ToString("N")[..8]
            : slug;
    }

    public static string SanitizeTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return "Interactive View";
        }

        var sb = new StringBuilder(Math.Min(rawTitle.Length, 64));
        foreach (char c in rawTitle)
        {
            if (c is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        string cleaned = Regex.Replace(sb.ToString().Trim(), @"\s{2,}", " ");
        if (cleaned.Length > 60)
        {
            cleaned = cleaned[..57] + "...";
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "Interactive View" : cleaned;
    }

    public static (bool Valid, string Error) ValidateHtmlPayload(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return (false, "Artifact HTML content was empty.");
        }

        int byteCount = Encoding.UTF8.GetByteCount(html);
        if (byteCount > MaxHtmlBytes)
        {
            return (false, $"Artifact HTML is too large ({byteCount:N0} bytes; limit is {MaxHtmlBytes:N0} bytes). Keep widgets compact with vanilla JS and inline SVG/Canvas/MathML.");
        }

        return (true, string.Empty);
    }

    public const string StandaloneOuterShellCsp =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
        "img-src data: blob:; media-src data: blob:; font-src data:; " +
        "frame-src 'self' about:; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; webrtc 'block';";

    private static readonly Regex SafeKatexFontPathRegex = new(
        @"^/katex/fonts/[A-Za-z0-9_\-]+\.woff2$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string? ResolveVendorDirectory()
    {
        string baseDirCandidate = Path.Combine(AppContext.BaseDirectory, "Assets", "vendor");
        if (Directory.Exists(baseDirCandidate) && File.Exists(Path.Combine(baseDirCandidate, "nav-chart.js")))
        {
            return Path.GetFullPath(baseDirCandidate);
        }

#if DEBUG
        var debugCandidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "Assets", "vendor"),
            Path.Combine(Directory.GetCurrentDirectory(), "SkydiveWin", "Assets", "vendor")
        };

        foreach (string dir in debugCandidates)
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "nav-chart.js")))
            {
                return Path.GetFullPath(dir);
            }
        }
#endif

        return null;
    }

    public static string SanitizeExportFileName(string? rawTitle)
    {
        string slug = NormalizeId(rawTitle);
        return string.IsNullOrWhiteSpace(slug) ? "navigator-view.html" : $"{slug}.html";
    }

    public static ArtifactAppearance ParseAppearance(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "floating" or "card" => ArtifactAppearance.Floating,
            "window" or "framed" => ArtifactAppearance.Window,
            _ => ArtifactAppearance.Margin
        };

    public static ArtifactTheme ParseTheme(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "light" or "paper" => ArtifactTheme.Light,
            "dark" => ArtifactTheme.Dark,
            _ => ArtifactTheme.Auto
        };

    public static bool ResolveIsLightTheme(ArtifactTheme theme, bool sampledLightBackground) =>
        theme switch
        {
            ArtifactTheme.Light => true,
            ArtifactTheme.Dark => false,
            _ => sampledLightBackground
        };

    /// <summary>
    /// Builds the trusted outer shell document hosting the model's HTML inside an opaque-origin
    /// sandboxed iframe (`sandbox="allow-scripts"`, blocking modals, popups, print, and top navigation).
    /// Supports adaptive light/dark paper palettes and transparent canvas compositing.
    /// </summary>
    public static string BuildOuterShellHtml(
        string rawModelHtml,
        bool includeVendorAssets = false,
        bool isLightTheme = false,
        bool transparentBackground = false)
    {
        string innerDoc = BuildInnerSrcDocHtml(rawModelHtml, includeVendorAssets, isLightTheme, transparentBackground);
        string encodedSrcDoc = WebUtility.HtmlEncode(innerDoc);
        string colorScheme = isLightTheme ? "light" : "dark";
        string shellBg = transparentBackground
            ? "transparent"
            : isLightTheme ? "#FFFFFF" : "#0B1220";

        return $$"""
            <!DOCTYPE html>
            <html lang="en" data-theme="{{colorScheme}}">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="{{OuterShellCsp}}">
            <style>
            :root { color-scheme: {{colorScheme}}; }
            html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; background: {{shellBg}}; }
            #nav-frame { border: 0; width: 100%; height: 100%; display: block; background: {{shellBg}}; }
            </style>
            <script>
            window.__navErrors = [];
            var __lastBridgeMs = 0;
            window.addEventListener('message', function (ev) {
              try {
                var frame = document.getElementById('nav-frame');
                if (!frame || ev.source !== frame.contentWindow || !ev.data || typeof ev.data !== 'object') return;
                if (ev.data.__navDiag === true && typeof ev.data.msg === 'string') {
                  if (window.__navErrors.length < 8) {
                    window.__navErrors.push(ev.data.msg.slice(0, 260));
                  }
                  return;
                }
                if (ev.data.__navBridge === true && window.chrome && window.chrome.webview) {
                  if (!navigator.userActivation || !navigator.userActivation.isActive) return;
                  var now = Date.now();
                  if (now - __lastBridgeMs < 300) return;
                  var act = ev.data.action;
                  if (act === 'copyText' && typeof ev.data.text === 'string') {
                    __lastBridgeMs = now;
                    window.chrome.webview.postMessage(JSON.stringify({ action: 'copyText', text: ev.data.text.slice(0, 17000) }));
                  } else if (act === 'pulseHighlight' && typeof ev.data.x === 'number' && typeof ev.data.y === 'number') {
                    __lastBridgeMs = now;
                    window.chrome.webview.postMessage(JSON.stringify({
                      action: 'pulseHighlight',
                      x: ev.data.x,
                      y: ev.data.y,
                      width: typeof ev.data.width === 'number' ? ev.data.width : null,
                      height: typeof ev.data.height === 'number' ? ev.data.height : null,
                      label: typeof ev.data.label === 'string' ? ev.data.label.slice(0, 80) : null,
                      color: typeof ev.data.color === 'string' ? ev.data.color.slice(0, 20) : null
                    }));
                  }
                }
              } catch (_) {}
            });
            </script>
            </head>
            <body>
            <iframe id="nav-frame" allowtransparency="true" sandbox="allow-scripts" referrerpolicy="no-referrer" srcdoc="{{encodedSrcDoc}}"></iframe>
            </body>
            </html>
            """;
    }

    private static string BuildBaseStyles(bool isLightTheme, bool transparentBackground)
    {
        if (isLightTheme)
        {
            string bgVal = transparentBackground ? "transparent" : "#FFFFFF";
            return $$"""
                <style>
                :root {
                  color-scheme: light;
                  --bg: {{bgVal}};
                  --surface: rgba(248, 250, 252, 0.90);
                  --surface-2: rgba(241, 245, 249, 0.94);
                  --border: rgba(15, 23, 42, 0.14);
                  --text: #0F172A;
                  --muted: #475569;
                  --accent: #0284C7;
                  --emerald: #059669;
                  --amber: #D97706;
                  --rose: #E11D48;
                }
                * { box-sizing: border-box; }
                html, body {
                  margin: 0;
                  padding: 10px 12px;
                  background: var(--bg);
                  color: var(--text);
                  font-family: 'Segoe UI Variable Text', 'Segoe UI', system-ui, -apple-system, sans-serif;
                  font-size: 13px;
                  line-height: 1.48;
                  overflow-x: hidden;
                }
                h1, h2, h3, h4 { margin: 0 0 6px 0; font-weight: 600; color: #0F172A; }
                p { margin: 0 0 8px 0; color: #334155; }
                button {
                  background: var(--surface-2);
                  color: var(--text);
                  border: 1px solid var(--border);
                  border-radius: 7px;
                  padding: 5px 11px;
                  font: inherit;
                  cursor: pointer;
                }
                button:hover { border-color: var(--accent); background: rgba(224, 242, 254, 0.72); }
                input[type="range"] { accent-color: var(--accent); cursor: pointer; }
                code, pre { font-family: 'Cascadia Mono', Consolas, monospace; color: #0F172A; }
                math { font-size: 1.06em; }
                .katex { color: #0F172A; }
                ::-webkit-scrollbar { width: 6px; height: 6px; }
                ::-webkit-scrollbar-track { background: transparent; }
                ::-webkit-scrollbar-thumb { background: rgba(15, 23, 42, 0.18); border-radius: 4px; }
                </style>
                """;
        }

        string darkBg = transparentBackground ? "transparent" : "#0B1220";
        return $$"""
            <style>
            :root {
              color-scheme: dark;
              --bg: {{darkBg}};
              --surface: rgba(19, 29, 49, 0.88);
              --surface-2: rgba(27, 40, 66, 0.92);
              --border: rgba(148, 163, 184, 0.22);
              --text: #F1F5F9;
              --muted: #94A3B8;
              --accent: #38BDF8;
              --emerald: #34D399;
              --amber: #FBBF24;
              --rose: #FB7185;
            }
            * { box-sizing: border-box; }
            html, body {
              margin: 0;
              padding: 12px 14px;
              background: var(--bg);
              color: var(--text);
              font-family: 'Segoe UI Variable Text', 'Segoe UI', system-ui, -apple-system, sans-serif;
              font-size: 13.5px;
              line-height: 1.5;
              overflow-x: hidden;
            }
            h1, h2, h3, h4 { margin: 0 0 8px 0; font-weight: 600; color: #F8FAFC; }
            p { margin: 0 0 10px 0; color: #CBD5E1; }
            button {
              background: var(--surface-2);
              color: var(--text);
              border: 1px solid var(--border);
              border-radius: 7px;
              padding: 6px 12px;
              font: inherit;
              cursor: pointer;
            }
            button:hover { border-color: var(--accent); }
            input[type="range"] { accent-color: var(--accent); cursor: pointer; }
            code, pre { font-family: 'Cascadia Mono', Consolas, monospace; }
            math { font-size: 1.08em; }
            .katex { color: #F8FAFC; }
            ::-webkit-scrollbar { width: 7px; height: 7px; }
            ::-webkit-scrollbar-track { background: transparent; }
            ::-webkit-scrollbar-thumb { background: #334155; border-radius: 4px; }
            </style>
            """;
    }

    private const string AutoRenderMathInitScript = """
            <script>
            document.addEventListener('DOMContentLoaded', function () {
              try {
                if (typeof window.renderMathInElement === 'function') {
                  window.renderMathInElement(document.body, {
                    delimiters: [
                      { left: '$$', right: '$$', display: true },
                      { left: '$', right: '$', display: false },
                      { left: '\\(', right: '\\)', display: false },
                      { left: '\\[', right: '\\]', display: true }
                    ],
                    throwOnError: false
                  });
                }
              } catch (_) {}
            });
            </script>
            """;

    public static string BuildInnerSrcDocHtml(
        string rawModelHtml,
        bool includeVendorAssets = false,
        bool isLightTheme = false,
        bool transparentBackground = false)
    {
        // Note: Multiple CSP meta tags strictly intersect in Chromium, so even if model HTML includes
        // its own <meta> or <base>, this leading strict CSP + base-uri 'none' cannot be weakened.
        string vendorTags = includeVendorAssets
            ? $"""
                <link rel="stylesheet" href="{VendorOrigin}/katex/katex.min.css">
                <script src="{VendorOrigin}/katex/katex.min.js"></script>
                <script src="{VendorOrigin}/katex/auto-render.min.js"></script>
                <script src="{VendorOrigin}/nav-chart.js"></script>
                {AutoRenderMathInitScript}
                """
            : string.Empty;

        string themeAttr = isLightTheme ? "light" : "dark";
        string baseStyles = BuildBaseStyles(isLightTheme, transparentBackground);

        return $$"""
            <!DOCTYPE html>
            <html lang="en" data-theme="{{themeAttr}}">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="{{StrictCsp}}">
            {{baseStyles}}
            {{vendorTags}}
            <script>
            {{DocumentCreatedGuardScript}}
            </script>
            </head>
            <body>
            {{rawModelHtml}}
            </body>
            </html>
            """;
    }

    /// <summary>
    /// Builds a 100% self-contained standalone HTML file wrapping the model's HTML inside the same
    /// opaque-origin sandboxed iframe (`sandbox="allow-scripts"`) as live rendering, with bundled offline
    /// KaTeX CSS/JS/WOFF2 fonts and NavChart inlined so saved artifacts stay sandboxed and work offline anywhere.
    /// </summary>
    public static string BuildStandaloneExportHtml(
        string title,
        string rawModelHtml,
        string? vendorDir = null,
        bool isLightTheme = false)
    {
        string safeTitle = WebUtility.HtmlEncode(SanitizeTitle(title));
        string? resolvedVendor = vendorDir ?? ResolveVendorDirectory();

        var inlinedAssets = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(resolvedVendor) && Directory.Exists(resolvedVendor))
        {
            string katexDir = Path.Combine(resolvedVendor, "katex");
            string katexCssPath = Path.Combine(katexDir, "katex.min.css");
            if (File.Exists(katexCssPath))
            {
                string css = InlineKatexCssFonts(File.ReadAllText(katexCssPath, Encoding.UTF8), katexDir);
                inlinedAssets.AppendLine("<style>");
                inlinedAssets.AppendLine(EscapeStyleTagBody(css));
                inlinedAssets.AppendLine("</style>");
            }

            AppendInlineScript(inlinedAssets, Path.Combine(katexDir, "katex.min.js"));
            AppendInlineScript(inlinedAssets, Path.Combine(katexDir, "auto-render.min.js"));
            AppendInlineScript(inlinedAssets, Path.Combine(resolvedVendor, "nav-chart.js"));
            inlinedAssets.AppendLine(AutoRenderMathInitScript);
        }

        string themeAttr = isLightTheme ? "light" : "dark";
        string exportBg = isLightTheme ? "#FFFFFF" : "#0B1220";
        string baseStyles = BuildBaseStyles(isLightTheme, transparentBackground: false);

        string innerDoc = $$"""
            <!DOCTYPE html>
            <html lang="en" data-theme="{{themeAttr}}">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="{{StandaloneExportCsp}}">
            {{baseStyles}}
            {{inlinedAssets}}
            <script>
            {{StandaloneWebRtcGuardScript}}
            </script>
            </head>
            <body>
            {{rawModelHtml}}
            </body>
            </html>
            """;

        string encodedSrcDoc = WebUtility.HtmlEncode(innerDoc);

        return $$"""
            <!DOCTYPE html>
            <html lang="en" data-theme="{{themeAttr}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="{{StandaloneOuterShellCsp}}">
            <title>{{safeTitle}} · Navigator</title>
            <style>
            :root { color-scheme: {{themeAttr}}; }
            html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; background: {{exportBg}}; }
            #nav-frame { border: 0; width: 100%; height: 100%; display: block; background: {{exportBg}}; }
            </style>
            </head>
            <body>
            <iframe id="nav-frame" sandbox="allow-scripts" referrerpolicy="no-referrer" srcdoc="{{encodedSrcDoc}}"></iframe>
            </body>
            </html>
            """;
    }

    private static string InlineKatexCssFonts(string css, string katexDir)
    {
        return Regex.Replace(
            css,
            @"url\((?:""|')?fonts/([A-Za-z0-9_\-]+\.woff2)(?:""|')?\)",
            match =>
            {
                string fileName = match.Groups[1].Value;
                string fullPath = Path.Combine(katexDir, "fonts", fileName);
                if (!File.Exists(fullPath))
                {
                    return match.Value;
                }

                string b64 = Convert.ToBase64String(File.ReadAllBytes(fullPath));
                return $"url(data:font/woff2;base64,{b64})";
            },
            RegexOptions.CultureInvariant);
    }

    private static void AppendInlineScript(StringBuilder sb, string scriptPath)
    {
        if (!File.Exists(scriptPath))
        {
            return;
        }

        string js = File.ReadAllText(scriptPath, Encoding.UTF8);
        sb.AppendLine("<script>");
        sb.AppendLine(EscapeScriptTagBody(js));
        sb.AppendLine("</script>");
    }

    private static string EscapeScriptTagBody(string js) =>
        js.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

    private static string EscapeStyleTagBody(string css) =>
        css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedNavigationUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        string trimmed = uri.Trim();
        return trimmed.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("about:srcdoc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedResourceUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        string trimmed = uri.Trim();
        if (trimmed.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("about:srcdoc", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("%2f", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            && parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && parsed.Host.Equals(VendorHost, StringComparison.OrdinalIgnoreCase)
            && parsed.IsDefaultPort
            && string.IsNullOrEmpty(parsed.Query)
            && string.IsNullOrEmpty(parsed.Fragment))
        {
            string path = parsed.AbsolutePath;
            return path.Equals("/nav-chart.js", StringComparison.Ordinal)
                || path.Equals("/katex/katex.min.js", StringComparison.Ordinal)
                || path.Equals("/katex/katex.min.css", StringComparison.Ordinal)
                || path.Equals("/katex/auto-render.min.js", StringComparison.Ordinal)
                || SafeKatexFontPathRegex.IsMatch(path);
        }

        return false;
    }

    public static (double Left, double Top, double Width, double Height) ComputeSafePlacement(
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double? requestedLeftDip,
        double? requestedTopDip,
        double requestedWidthDip,
        double requestedHeightDip,
        int existingWidgetCount = 0)
    {
        bool hasExplicitPosition = requestedLeftDip.HasValue && requestedTopDip.HasValue;
        double bottomReserve = hasExplicitPosition ? ExplicitBottomSafeReserveDip : BottomSafeReserveDip;

        double maxAllowedW = Math.Max(MinWidthDip, Math.Min(MaxWidthDip, workWidth - 20));
        double maxAllowedH = Math.Max(MinHeightDip, Math.Min(MaxHeightDip, workHeight - bottomReserve - 16));

        double w = Math.Clamp(requestedWidthDip > 0 ? requestedWidthDip : DefaultWidthDip, MinWidthDip, maxAllowedW);
        double h = Math.Clamp(requestedHeightDip > 0 ? requestedHeightDip : DefaultHeightDip, MinHeightDip, maxAllowedH);

        double maxLeft = workLeft + Math.Max(8, workWidth - w - 8);
        double maxTop = workTop + Math.Max(8, workHeight - h - bottomReserve);

        double left;
        double top;
        if (hasExplicitPosition)
        {
            // Honor explicit margin/side coordinates without shoving widgets onto document text for a closed approval card.
            left = Math.Clamp(requestedLeftDip!.Value, workLeft + 8, maxLeft);
            top = Math.Clamp(requestedTopDip!.Value, workTop + 8, maxTop);
        }
        else
        {
            // Default auto-placement cascades cleanly on the mid-right away from MainWindow and ApprovalWindow.
            double cascade = (existingWidgetCount % 3) * 28.0;
            left = Math.Clamp(workLeft + workWidth - w - 24 - cascade, workLeft + 12, maxLeft);
            top = Math.Clamp(workTop + 72 + cascade, workTop + 12, maxTop);

            double approvalLeft = workLeft + workWidth - ApprovalSafeWidthDip;
            double approvalTop = workTop + workHeight - ApprovalSafeHeightDip;
            bool overlapsApproval = left + w > approvalLeft && top + h > approvalTop;
            if (overlapsApproval)
            {
                double raisedTop = approvalTop - h - 12;
                if (raisedTop >= workTop + 12)
                {
                    top = raisedTop;
                }
                else
                {
                    double shiftedLeft = approvalLeft - w - 12;
                    if (shiftedLeft >= workLeft + 12)
                    {
                        left = shiftedLeft;
                    }
                    else
                    {
                        top = workTop + 12;
                    }
                }
            }
        }

        return (Math.Round(left), Math.Round(top), Math.Round(w), Math.Round(h));
    }
}
