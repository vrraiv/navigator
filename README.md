# Navigator

Navigator is a native Windows 11 desktop assistant built with .NET 8 and WPF, inspired by Skydive. It combines real-time visual perception, live Windows UI Automation grounding, local Push-to-Talk voice input, click-through onscreen annotations, sandboxed interactive WebView2 artifacts, zero-token background screen watchers, and reusable plain-English voice routines — powered by the Anthropic Claude Messages API (`/v1/messages` with SSE streaming).

---

## Core Capabilities

### 1. Precision Desktop Automation & Safety
- **UIA-grounded interaction + Smart Zoom:** Captures the primary display at aspect-preserving resolution (up to `1568px` long edge, `<= 1.12 MP` budget under `PerMonitorV2` DPI awareness) paired with snapshot-versioned UI Automation metadata (`UiAutomationService`). Clicks and typing resolve live control bounds at action time, verify keyboard focus before typing a single character, and automatically request a 1:1 native pixel **Smart Zoom** crop on dense or unindexed targets.
- **Structure-normalized drift guard & self-window evasion:** Aborts clicks safely if the target window shifts or changes underneath the cursor (while filtering out blinking text carets), and automatically hides/evades Navigator's own windows so `SendInput` hits the underlying app cleanly.
- **Hardened PowerShell & Recycle Bin floor:**
  - `query_powershell`: AST-validated read-only queries with FileSystem-only runtime proxies, credential/token path denylist, and scrubbed child environment variables.
  - `recycle_files`: Moves unwanted files/shortcuts safely to the Windows Recycle Bin (fixed drives only, protected system/AppData roots, size/count caps). It asks first for a folder, or once more than 3 items have been passed to it in one request, and the card lists every resolved path.
  - `run_powershell_mutate`: Always requires explicit confirmation via a capture-excluded `ApprovalWindow` (`Ctrl+Shift+Y` / `Ctrl+Shift+N`, no timeout by default for scripts).
- **Command-surface approval:** Typed text, key presses other than plain navigation, and clicks that run or paste are held for approval when they target a terminal, the Run dialog or a window running as administrator. The approval card shows the full text. The check reads the live window at the moment of input, has no setting to turn it off, and refuses when no approval prompt is available. Terminals are recognized from a list of known programs and window classes, with a best-effort check for terminal panes in editors. The check does not yet cover Start search, the Explorer address bar or a terminal that is not on the list.
- **Request and content separation:** The user's request is sent as its own last block on every turn, apart from the screenshot, the UI Automation snapshot and tool output. The system prompt treats everything else as content that can never set a new goal, and it tells the model to rely on the position of the request block. As a second layer, text that imitates the request marker is rewritten on a best-effort basis. These measures lower the chance that on-screen text steers the agent, but they cannot rule it out.
- **Sensitive fields:** Navigator refuses to type into password fields and into fields for card or bank details. It relies on what UI Automation reports for the control, with whole-word labels as a second signal, and it never shows or logs the text. There is no approval option for these fields; the user fills them in.
- **Local data leaving:** After `query_powershell` or an approved script has returned anything in a conversation, typing or pasting into a browser or a mail or chat app is held for approval, and the card shows the full text. One approval covers the same page for the rest of that request: the same window showing the same title. Later text into that page is not shown, and a different tab or site asks again. This check covers the file-query route only: text read off the screen or copied between apps is not tracked.
- **Consequential clicks:** A click on a button whose label says that it pays, grants a permission, deletes or submits is held for approval (`GateConsequentialClicks`). The labels are English and come from the app itself, so the check helps on honest sites only. For a click by position, the label comes from the elements Navigator listed at the start of the turn and from a live read under the pointer. In a browser the live read returns the whole page, so a button that appeared after the turn began is not caught there. Pressing `Enter` to submit an ordinary web form is not covered, and neither are labels outside the list, such as Run or Install. Cookie banner buttons such as Accept all are left out on purpose.
- **Status while waiting:** Whenever an approval card is on screen, the status reads "Needs your OK" and a status line says what Navigator is waiting for. After the answer it says what happened: continuing, skipped, or no answer in time.
- **Messaging Send Guard:** Detects mail/chat apps (Gmail, Outlook, Slack, Teams, Discord, etc.) and requires confirmation before `Enter`, `Ctrl+Enter`, `Alt+S`, embedded newlines, or clicking `Send`/`Post`/`Reply` buttons (3-minute default countdown).
- **Tier-0 local fast path:** Common exact media/volume/window shortcuts execute locally in `<50ms` using zero API tokens.

### 2. Local Push-to-Talk Voice & "Point & Ask"
- **Offline Whisper.net transcription (`VoiceService`):** Records 16 kHz mono audio via `NAudio` while holding `Right Alt` (or tap/hold the Mic button) and transcribes locally on GPU (CUDA 13/12 auto-detection with automatic Vulkan GPU fallback when CUDA Toolkit isn't installed) or CPU. Runs full `ggml-large-v3-turbo.bin` on any GPU with `>= 3.8 GB` VRAM (including 6 GB RTX 3060 laptops and 10 GB RTX 3080 desktops) and downloads the selected model to `%LocalAppData%\SkydiveWin\models\` on first use.
- **Cursor-aware Point & Ask:** Captures the cursor's physical position, underlying external window, and UIA hit-test label at the exact instant voice recording begins, attaching a fresh 1:1 `480×320` crop centered on what you were pointing at.

### 3. Conversational Streaming & Rolling Thread Memory
- **SSE Streaming (`ClaudeAgentClient`):** Streams `/v1/messages` via `HttpCompletionOption.ResponseHeadersRead` with per-event idle timeouts, `ping` heartbeat handling, mid-stream error recovery, live HUD progress (*"Building interactive view..."*), and **TTFT + true generation `tok/s`** metrics tucked behind the quiet `i` hover popover.
- **Rolling multi-turn threads & opt-in model escalation (`AgentController`):** Follow-ups (*"Add a K slider to that chart"*, *"Try again, I missed the approval"*) preserve append-only conversation history, signed `thinking`/`redacted_thinking` blocks, prompt cache breakpoints, and server-side `clear_tool_uses_20250919` context editing — with safe rollback on mid-stream cancellation and `is_error` recovery on mid-tool cancellation. If the default model hits `EscalationFailureThreshold` consecutive stalled/error turns, Navigator can prompt to escalate to `EscalationModel` (default `claude-sonnet-4-6`) with a clean thinking-free handoff and accurate per-model billing. Start a fresh thread anytime via the `+` button in the header bar.
- **Accurate per-request cost tracking & usage ledger (`ModelPricing`, `UsageLedger`, `SpendLimitTracker`):** Both agent turns and background screen watchers price each request through one canonical model-ID price table (including Haiku 5.5's `>100,000` prompt-token tier, evaluated per request). Models not in the table display `"price unknown"` in the info popover and are costed against `MaxCostUsd`, `MaxSessionCostUsd`, and `MaxDailyCostUsd` at the highest rates in the table so a spend limit stops early rather than late (optional `*CostPerMillionTokens` overrides apply only to an unlisted primary model). The daily limit (`MaxDailyCostUsd`) resets at **midnight UTC** to match the Anthropic Console. Every request — including interrupted streams after `message_start`, estimating streamed output if `message_delta` never arrived — appends one JSON line to `%LocalAppData%\Navigator\usage-ledger.jsonl` (outside `app\`, preserved across reinstalls) with timestamps, models, token counts, tiers, and costs, and never any prompt or screen text.

### 4. Onscreen Annotations & Sandboxed Interactive Artifacts
- **Sticky click-through annotations (`OverlayWindow`):** Draws translucent highlights, boxes, arrows, spotlights, floating callouts, and paper-adaptive `margin_note` (left accent bar + optional curved Bezier leader line), `underline`, and `bracket` styles (`draw_annotation`) that follow anchored windows via Win32 `SetWinEventHook` (`WindowAnchorTracker`), hide when minimized, and dismiss via the floating `AnnotationDismissBar` or `Ctrl+Shift+C`. Press `Ctrl+Alt+S` to lasso a specific screen area.
- **Chromeless, paper-adaptive WebView2 artifacts (`render_artifact`):** Hosts interactive HTML/CSS/SVG/Canvas/JS visualizations via DirectComposition `WebView2CompositionControl` (`AllowsTransparency="True"`) inside an opaque-origin `<iframe sandbox="allow-scripts" srcdoc>` with strict CSP, WebRTC blocking, and zero external internet access. Defaults to `appearance: "margin"` and `theme: "auto"` — sampling the median background color behind the placement rect so overlays blend seamlessly into white PDFs or dark IDEs with hover-only controls (`⠿` drag, `⬇` save, `📌` pin, `✕` close), plus optional `floating` glass card and compact `window` modes.
- **Bundled offline KaTeX & theme-aware `NavChart` + Save as HTML:** Ships MIT-licensed KaTeX v0.16.11 (CSS/JS + 20 WOFF2 math fonts) and `nav-chart.js` (auto light/dark SVG line/bar/scatter charts) locally over a locked-down `https://navigator.local` virtual host. Click **Save (`⬇`)** to export a self-contained, sandboxed standalone `.html` file with all vendor assets and fonts inlined.
- **Safe click-triggered widget bridge (`WidgetBridgePolicy`):** Interactive widget buttons can call `NavigatorBridge.copyText(text)` (trailing newlines stripped, 16 KB cap, capture-excluded confirmation dialog for multi-line text, 60-char toast preview) or `NavigatorBridge.pulseHighlight(...)` (strictly clamped to the anchored window and tagged with `[WidgetTitle]`). Direct keystroke injection from widgets is intentionally excluded.

### 5. Zero-Token Screen Watchers & Reusable Voice Routines
- **Ambient screen watchers (`ScreenWatcherService`):** Ask Navigator to monitor a build, terminal, or lassoed region (`watch_screen`, `change` or `settle` mode). Polls via occlusion-proof Win32 `PrintWindow` on a single shared timer at **0 API tokens while idle**, skips minimized/cloaked/DRM frames, filters blinking carets, auto-pauses on Windows lock/session switch, and rate-limits optional 1-turn **tool-less** AI condition checks (`WatcherVerifyModel`, default Haiku) to at most 1 call/minute before firing a desktop toast and chime.
- **Plain-English voice & tray routines (`RoutineService`):** Ask Navigator to save a task as a routine (`save_routine`) to open a capture-excluded review editor (`RoutineEditorWindow`) storing ONLY editable plain-English goals and steps in `%LocalAppData%\Navigator\routines.json` (never raw tool JSON, scripts, or screenshots). Replay from the system tray **Routines** submenu or by speaking its trigger phrase (gated by an explicit confirmation strip to prevent speech misfires), always enforcing normal approval and send-guard policies.

---

## Prerequisites & Configuration

- **OS:** Windows 10 (2004+) or Windows 11 (designed for single-display primary monitor setups, including 4K high-DPI displays).
- **SDK:** .NET 8 SDK or later, needed only to build (`net8.0-windows10.0.17763.0`). The installed app carries its own .NET runtime.
- **WebView2 Runtime:** Microsoft Edge WebView2 Runtime (pre-installed on Windows 11; interactive artifacts gracefully omit themselves if absent).
- **API Key:** Set `ANTHROPIC_API_KEY` in your environment, a `.env` file in the repository root, or `%LocalAppData%\Navigator\.env`:

```powershell
$env:ANTHROPIC_API_KEY = "sk-ant-..."
```

Runtime defaults live in `SkydiveWin/appsettings.json`:

```json
{
  "Model": "claude-haiku-5-5",
  "WatcherVerifyModel": "claude-haiku-5-5",
  "EnableModelEscalation": true,
  "EscalationModel": "claude-sonnet-5-6",
  "EscalationFailureThreshold": 3,
  "AskBeforeEscalating": true,
  "Effort": "medium",
  "MaxTurns": 35,
  "MaxCostUsd": 1.00,
  "MaxSessionCostUsd": 3.00,
  "MaxDailyCostUsd": 5.00,
  "CaptureMaxLongEdge": 1568,
  "ApprovalTimeoutSeconds": 0,
  "SendGuardTimeoutSeconds": 180,
  "ThreadIdleResetMinutes": 15,
  "StreamIdleTimeoutSeconds": 90,
  "PushToTalkHotkey": "RightAlt",
  "ToggleWindowHotkey": "Ctrl+Alt+Space",
  "RegionSelectHotkey": "Ctrl+Alt+S",
  "ClearAnnotationsHotkey": "Ctrl+Shift+C",
  "WhisperModel": "auto",
  "GateMessagingSend": true,
  "GateConsequentialClicks": true
}
```

---

## Building, Testing, and Fresh-Checkout Install

```powershell
# 1. Build Release (restores NuGet packages automatically on a fresh checkout)
dotnet build SkydiveWin.sln -c Release

# 2. Run the headless xUnit test suite
dotnet test SkydiveWin.Tests\SkydiveWin.Tests.csproj -c Release

# 3. Publish & install clickable Navigator.exe to %LocalAppData%\Navigator\app\
#    with Desktop + Start Menu shortcuts (and optional live --verify-overlay check)
.\scripts\install-local.ps1 -Verify

# Or launch directly from source without installing
dotnet run --project SkydiveWin -c Release

# Uninstall local binary & shortcuts cleanly
.\scripts\install-local.ps1 -Uninstall
```

The script publishes a self-contained app, so that the install is the same on every device regardless of which .NET runtimes are present or where they are. Only the build step needs an SDK, for which the script uses the first `dotnet` that has an SDK: the one on `PATH`, then `%LocalAppData%\Microsoft\dotnet`, then `%ProgramFiles%\dotnet`.

Because each install replaces the app folder and carries over `.env` and `logs\` while leaving data outside `app\` (such as `%LocalAppData%\Navigator\user-settings.json`, `usage-ledger.jsonl`, and `routines.json`) untouched, per-user overrides belong in `%LocalAppData%\Navigator\user-settings.json` (layered over `SkydiveWin/appsettings.json`), not in the installed `app\` copy. Saving a change from the Settings window rewrites `user-settings.json` as formatted JSON (so comments and unknown keys are dropped when a setting changes).

The interactive widget check in `-Verify` needs an active display, which is why it is reported as `Skipped` rather than passed in a locked or disconnected Remote Desktop session.

---

## Keyboard Shortcuts & Controls

| Shortcut | Action |
|---|---|
| **Hold `Right Alt`** (or click/hold Mic) | Push-to-Talk voice input (+ Point & Ask cursor capture) |
| **`Ctrl+Alt+Space`** | Show / hide Navigator floating bar to system tray |
| **`Ctrl+Alt+S`** | Lasso a screen area for focused questions, annotations, or watchers |
| **`Ctrl+Shift+C`** | Dismiss pinned highlights and open interactive widgets |
| **`Ctrl+Shift+Y` / `Ctrl+Shift+N`** | Approve / Deny an active safety confirmation card |
| **`Esc` × 2** or **`Ctrl+Shift+Esc`** | Global kill-switch — cancels streaming, tools, voice, or open dialogs immediately |

---

## Project Layout

```text
navigator/
├── SkydiveWin.sln
├── SkydiveWin/
│   ├── SkydiveWin.csproj
│   ├── app.manifest                     # PerMonitorV2 DPI awareness
│   ├── appsettings.json                 # Runtime defaults & hotkeys
│   ├── Assets/vendor/                   # Bundled offline KaTeX v0.16.11 (MIT) + nav-chart.js
│   ├── App.xaml / .cs                   # Composition root & --verify-overlay / --verify-live
│   ├── MainWindow.xaml / .cs            # Layered translucent glass command bar & info popover
│   ├── OverlayWindow.xaml / .cs         # Click-through WDA_EXCLUDEFROMCAPTURE annotation canvas
│   ├── AnnotationDismissBar.xaml / .cs  # Floating dismiss pill for pinned overlays & widgets
│   ├── ApprovalWindow.xaml / .cs        # Capture-excluded confirmation card (scripts & send-guard)
│   ├── ArtifactWidgetWindow.xaml / .cs  # Locked-down WebView2 host + Save as standalone HTML
│   ├── RegionSelectWindow.xaml / .cs    # Ctrl+Alt+S screen area lasso selector
│   ├── RoutineEditorWindow.xaml / .cs   # Capture-excluded plain-English routine review editor
│   ├── Interop/
│   │   └── NativeMethods.cs             # Win32 User32, GDI32, DWM, Shell, and PrintWindow P/Invoke
│   ├── Models/
│   │   ├── AgentModels.cs               # Run states, overlay accents, TTFT/tok/s/cost snapshots
│   │   ├── AnnotationModels.cs          # AnnotationSpec, SelectedScreenRegion, CursorPointContext
│   │   └── AppSettings.cs               # Settings loader, .env resolver, model cost table
│   └── Services/
│       ├── AgentController.cs           # Rolling-thread loop, guards, tools, watcher/routine hooks
│       ├── ArtifactHtmlSandbox.cs       # Sandbox iframe shell, CSP, vendor allowlist, HTML export
│       ├── ArtifactWidgetManager.cs     # UI-thread WebView2 lifecycle, anchoring, click evasion, bridge
│       ├── ClaudeAgentClient.cs         # Streaming SSE /v1/messages client + tool-less watcher check
│       ├── InputService.cs              # Win32 SendInput glide, clicks, chunked Unicode typing
│       ├── KillSwitchService.cs         # WH_KEYBOARD_LL kill-switch, PTT, and approval chords
│       ├── LocalFastPathService.cs      # Zero-token exact-match local media/volume fast path
│       ├── ModelPricing.cs              # Canonical model-ID price table, >100k tiering & unknown-model cap
│       ├── OverlayApprovalService.cs    # Coordinates ApprovalWindow & keyboard approval chords
│       ├── PowerShellSafety.cs          # AST validator, FileSystem read proxies, safe Recycle Bin
│       ├── RoutineService.cs            # Schema-validated plain-English routine store & matcher
│       ├── ScreenCaptureService.cs      # Aspect-safe <=1.12MP capture, Smart Zoom, drift guard
│       ├── ScreenWatcherService.cs      # Shared-timer PrintWindow watcher & 1/min AI check gate
│       ├── SendGuardPolicy.cs           # Messaging app detection & send action gating
│       ├── TrayIconService.cs           # Win32 Shell_NotifyIcon, WM_HOTKEY, Routines submenu
│       ├── UiAutomationService.cs       # Snapshot-versioned UIA extractor & live focus checks
│       ├── UsageLedger.cs               # Append-only JSONL usage ledger (%LocalAppData%\Navigator\)
│       ├── UserFacingFormatter.cs       # Plain-English error, hotkey & activity formatting
│       ├── VoiceService.cs              # Local NAudio + Whisper.net CUDA/CPU speech recognition
│       ├── WidgetBridgePolicy.cs        # Bridge schema validator, rate limiter, anchor clamping
│       ├── WindowAnchorTracker.cs       # Shared owner-keyed WinEvent window anchor tracker
│       └── WindowFocusService.cs        # Reliable window restore & foreground focus verification
└── SkydiveWin.Tests/                    # Headless xUnit unit tests
```
