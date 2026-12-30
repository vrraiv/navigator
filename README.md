# Navigator

Navigator is a native Windows 11 desktop assistant built with .NET 8 and WPF, inspired by Skydive. It combines real-time visual perception, live Windows UI Automation grounding, local Push-to-Talk voice input, rich click-through onscreen annotations (including batch marks, paths, step badges, live connectors, and fade on scroll/window switch), sandboxed interactive WebView2 artifacts, a Settings window with spend limits and an accurate usage ledger, zero-token background screen watchers, and reusable plain-English voice routines — powered by the Anthropic Claude Messages API (`/v1/messages` with SSE streaming).

---

## Core Capabilities

### 1. Precision Desktop Automation & Safety
- **UIA-grounded interaction + Smart Zoom:** Captures the primary display at aspect-preserving resolution (up to `1568px` long edge, `<= 1.12 MP` budget under `PerMonitorV2` DPI awareness) paired with snapshot-versioned UI Automation metadata (`UiAutomationService`). Clicks and typing resolve live control bounds at action time, verify keyboard focus before typing a single character, and automatically request a 1:1 native pixel **Smart Zoom** crop on dense or unindexed targets.
- **Structure-normalized drift guard & self-window protection:** Aborts clicks safely if the target window shifts or changes underneath the cursor (while filtering out blinking text carets), evades Navigator's own floating windows during clicks, and refuses to click, type, scroll, drag, or send keys into any of Navigator's own windows, including the Settings window.
- **Hardened PowerShell & Recycle Bin floor:**
  - `query_powershell`: AST-validated read-only queries with FileSystem-only runtime proxies, credential/token path denylist, scrubbed child environment variables, and explicit refusal on `%LocalAppData%\Navigator\user-settings.json` and `usage-ledger.jsonl`.
  - `recycle_files`: Moves unwanted files/shortcuts safely to the Windows Recycle Bin (fixed drives only, protected system/AppData roots, protected settings/ledger files, size/count caps). It asks first for a folder, or once more than 3 items have been passed to it in one request, and the card lists every resolved path.
  - `run_powershell_mutate`: Always requires explicit confirmation via a capture-excluded `ApprovalWindow` (`Ctrl+Shift+Y` / `Ctrl+Shift+N`, no timeout by default for scripts).
- **Command-surface approval:** Typed text, key presses other than plain navigation, and clicks that run or paste are held for approval when they target a terminal, the Run dialog or a window running as administrator. The approval card shows the full text. On a terminal or the Run box, its heading reads "Run this in …" when `Enter` will follow or the text contains a line break, "Type this into …" when it will not, and "Press Enter in …" when only `Enter` is sent. On an administrator window that is not a terminal the heading stays "Type this into …". A right-click also asks first in a terminal, and in an editor that can host a terminal pane unless Navigator has identified the element under the pointer as something else, because a right-click there can paste. The check reads the live window at the moment of input, has no setting to turn it off, and refuses when no approval prompt is available. Terminals are recognized from a list of known programs and window classes, with a best-effort check for terminal panes in editors. The check does not yet cover Start search, the Explorer address bar, clipboard history or a terminal that is not on the list.
- **Protected settings & ledger files (`ProtectedFilePolicy`):** In addition to blocking PowerShell and Recycle Bin access, Navigator refuses to type, paste, or send file-modifying keys into any editor window showing `user-settings.json` or `usage-ledger.jsonl`, so the agent cannot raise its own spend limits or clear daily usage outside the Settings window. While a task is running, Navigator also holds these two files and its installed `appsettings.json` open so that no other program can write to them. An editor that tries to save one of them during a run reports an error; the save works again once the task ends, and the files can be read at any time. The editor check goes by file name, so a file with one of these names in another project is refused as well.
- **Request and content separation (`TrustBoundary`):** The user's request is sent as its own last block on every turn, apart from the screenshot, the UI Automation snapshot and tool output. The system prompt treats everything else as content that can never set a new goal, and it tells the model to rely on the position of the request block. As a second layer, text that imitates the request marker is rewritten on a best-effort basis. These measures lower the chance that on-screen text steers the agent, but they cannot rule it out.
- **Sensitive fields & "Your turn" handoff (`SensitiveFieldPolicy`):** Navigator refuses to type into password fields and into fields for card or bank details. It relies on what UI Automation reports for the control, with whole-word labels as a second signal, and it never shows or logs the text. There is no approval option for these fields; instead, Navigator pauses with a highlighted **"Your turn"** banner (and optional click-through target box on the field, exempt from the 24-mark cap and scroll/window-switch fade) so you can sign in, solve a CAPTCHA/2FA prompt, or fill payment details and click Continue. The banner names the app the pause is in. It leaves the window title out for the browsers Navigator knows by name (Chrome, Edge, Firefox, Brave, Arc, Opera, Vivaldi and Waterfox), because a page chooses its own title; another browser's title is still shown.
- **Local data leaving (`EgressPolicy`):** After `query_powershell` or an approved script has returned anything in a conversation, typing or pasting into a browser or a mail or chat app is held for approval, and the card shows the full text. One approval covers the same page for the rest of that request: the same window showing the same title. Later text into that page is not shown, and a different tab or site asks again. This check covers the file-query route only: text read off the screen or copied between apps is not tracked.
- **Consequential clicks (`ConsequentialClickPolicy`):** A click on a button whose label says that it pays, grants a permission, deletes or submits is held for approval (`GateConsequentialClicks`). The labels are English and come from the app itself, so the check helps on honest sites only. For a click by position, the label comes from the elements Navigator listed at the start of the turn and from a live read under the pointer. In a browser the live read returns the whole page, so a button that appeared after the turn began is not caught there. Pressing `Enter` to submit an ordinary web form is not covered, and neither are labels outside the list, such as Run or Install. Cookie banner buttons such as Accept all are left out on purpose.
- **Status while waiting:** Whenever an approval card is on screen, the status reads "Needs your OK" and a status line says what Navigator is waiting for. After the answer it says what happened: continuing, skipped, or no answer in time. If the Windows Quick Settings panel is open over a card, the mouse cannot reach the card; `Ctrl+Shift+Y` and `Ctrl+Shift+N` still work.
- **Messaging Send Guard (`SendGuardPolicy`):** Detects mail/chat apps (Gmail, Outlook, Slack, Teams, Discord, etc.) and requires confirmation before `Enter`, `Ctrl+Enter`, `Alt+S`, embedded newlines, or clicking `Send`/`Post`/`Reply` buttons (3-minute default countdown).
- **Tier-0 local fast path (`LocalFastPathService`):** Common exact media/volume/window shortcuts execute locally in `<50ms` using zero API tokens.

### 2. Local Push-to-Talk Voice & "Point & Ask"
- **Offline Whisper.net transcription (`VoiceService`, `VulkanDeviceSelector`):** Records 16 kHz mono audio via `NAudio` while holding `Right Alt` (or tap/hold the Mic button) and transcribes locally on GPU (CUDA 13/12 auto-detection with automatic Vulkan GPU fallback when CUDA Toolkit isn't installed, automatically preferring discrete GPUs over integrated graphics on hybrid laptops) or CPU. Runs full `ggml-large-v3-turbo.bin` on any GPU with `>= 3.8 GB` VRAM (including 6 GB RTX 3060 laptops and 10 GB RTX 3080 desktops) and downloads the selected model to `%LocalAppData%\SkydiveWin\models\` on first use.
- **Cursor-aware Point & Ask:** Captures the cursor's physical position, underlying external window, and UIA hit-test label at the exact instant voice recording begins, attaching a fresh 1:1 `480×320` crop centered on what you were pointing at.

### 3. Conversational Streaming, Settings Window & Accurate Cost Control
- **SSE Streaming (`ClaudeAgentClient`):** Streams `/v1/messages` via `HttpCompletionOption.ResponseHeadersRead` with per-event idle timeouts, `ping` heartbeat handling, mid-stream error recovery, live HUD progress (*"Building interactive view..."*), and **TTFT + true generation `tok/s`** metrics tucked behind the quiet `i` hover popover.
- **Rolling multi-turn threads & opt-in model escalation (`AgentController`, `ModelEscalationTracker`):** Follow-ups (*"Add a K slider to that chart"*, *"Try again, I missed the approval"*) preserve append-only conversation history, signed `thinking`/`redacted_thinking` blocks, prompt cache breakpoints, and server-side `clear_tool_uses_20250919` context editing — with safe rollback on mid-stream cancellation and `is_error` recovery on mid-tool cancellation. If the default model hits `EscalationFailureThreshold` consecutive stalled/error turns, Navigator can prompt to escalate to `EscalationModel` (default `claude-sonnet-5-6`) with a clean thinking-free handoff and accurate per-model billing. The switch is offered only when `EscalationModel` ranks above the current model in the price table; a model that is not in the table has no rank, so the offer is still made for it. Clear typed prompt text anytime with `Esc` or the inline `×` button, or start a fresh thread via the `+` button in the header bar.
- **Accurate per-request cost tracking & usage ledger (`ModelPricing`, `UsageLedger`, `SpendLimitTracker`):** Both agent turns and background screen watchers price each request through one canonical model-ID price table (including Haiku 5.5's `>100,000` prompt-token tier, evaluated per request). Models not in the table display `"price unknown"` in the info popover and are costed against `MaxCostUsd`, `MaxSessionCostUsd`, and `MaxDailyCostUsd` at the highest rates in the table so a spend limit stops early rather than late (optional `*CostPerMillionTokens` overrides apply only to an unlisted primary model). The daily limit (`MaxDailyCostUsd`) resets at **midnight UTC** to match the Anthropic Console. Every request — including interrupted streams after `message_start`, estimating streamed output if `message_delta` never arrived — appends one JSON line to `%LocalAppData%\Navigator\usage-ledger.jsonl` (outside `app\`, preserved across reinstalls) with timestamps, models, token counts, tiers, and costs, and never any prompt or screen text.
- **Settings window & layered user settings (`SettingsWindow`, `UserSettingsStore`, `TurnCostEstimator`):** Open Settings from the header gear button or system tray menu to choose the starting model by plain name, run-length presets (with live per-turn cost estimates computed from `usage-ledger.jsonl`), per-request / session / daily spend limits, effort, approval/send-guard timeouts, and hotkeys. Changes save to `%LocalAppData%\Navigator\user-settings.json` (layered over `appsettings.json`, preserved across reinstalls) and apply at the next request (or next new thread for the starting model) without restarting. The file can also be edited by hand, and it is read again at the next request whenever it has changed. An unknown key or a value of the wrong type is skipped and named in a warning in the activity feed. A file that cannot be parsed leaves the previous settings in force. A shortcut that breaks the rules under Keyboard Shortcuts is replaced by its default without a warning, and a hand-edited shortcut takes effect when Settings is next opened or at the next start. Seven keys are read once at start-up and need a restart: `WhisperModel`, `StreamIdleTimeoutSeconds`, `JpegQuality`, `CaptureMaxLongEdge`, `MaxUiElements`, `StartMinimizedToTray` and `ConfirmVoiceBeforeSend`. Safeguard switches (`GateMessagingSend`, `GateConsequentialClicks`) are intentionally excluded from the Settings window.

### 4. Rich Onscreen Annotations & Sandboxed Interactive Artifacts
- **Batch & single click-through annotations (`draw_annotations`, `draw_annotation`, `AnnotationLayout`, `OverlayWindow`):**
  - Place up to **12 marks in one turn** via `draw_annotations` (up to **24 pinned model marks** total; `clear_existing: true` replaces older marks) or a single mark via `draw_annotation`.
  - Supported styles: translucent `highlight`, `box`, `underline`, `bracket`, `arrow`, floating `callout`, paper-adaptive `margin_note` (left accent bar + optional curved Bezier leader line), `polyline` and smooth Catmull-Rom `freehand` paths (open or closed, solid or dashed, optional end arrowhead), numbered `step` badges (`1..99`, standalone or corner medallion on any mark, automatically continuing across calls), `connector` links between marks (`from_mark` / `to_mark` with live cross-window tracking across moves, hides, and closes), and single- or multi-cutout `spotlight` (`cutouts` `1..8`, or multiple spotlight marks combined cleanly).
  - **Approval-card safety:** While any approval card is open, all model-drawn marks (pinned, transient, and spotlight dimming) are hidden structurally and canvas geometry clips around the active card; `AnnotationSafetyPolicy` also blocks marks whose text imitates approval prompts (including NFKC and homoglyph folding). The text check looks at single marks and at pairs within one call, so it is a second layer behind the hiding rule. The model's own status text and closing summary appear in Navigator's status line and toast without that check.
  - **Window anchoring & automatic fade on scroll / window switch (`WindowAnchorTracker`, `ScrollDismissTracker`):** Pinned marks follow their anchored window when it moves and hide while it is minimized. Minimizing usually hands focus to another app's window, and in that case the marks fade as described below and do not return. Because a time-boxed experiment showed UIA `ScrollPattern` is absent/unreliable on Chrome and Edge PDF viewers and `PrintWindow` pixel tracking runs at `117–273 ms/frame` (see `docs/IMPLEMENTATION_PLAN.md`), anchored model marks and linked connectors instead **fade smoothly (`280 ms`)** whenever their window scrolls or loses focus to another external window:
    - Detects mouse wheel, two-finger **Precision Touchpad** scrolling (via on-demand `HWND_MESSAGE` HID Raw Input `0x0D/0x05` on a dedicated hook thread, so DirectManipulation apps like Edge, Chrome, and PDFs fade cleanly without UI-thread cursor stutter while ignoring 1-finger moves, 2-finger taps, pinch-to-zoom, palm rests, clickpad button drags, and 3-finger swipes), physical and agent-sent `PageUp` / `PageDown`, native scrollbars (`OBJID_VSCROLL` / `OBJID_HSCROLL`), and DPI-scaled scrollbar thumb drags / confirmed track clicks.
    - Selecting another external window (`EVENT_SYSTEM_FOREGROUND`) fades the previous window's marks while keeping marks alive when you click Navigator itself (to type a follow-up), open a popup/menu owned by the highlighted window, or touch the taskbar / Alt+Tab switcher. System-owned **"Your turn"** handoff highlights and marks on non-scrolled windows stay untouched. Marks on two windows therefore last only until either window is selected: the other window's marks fade, and a connector between them goes with them. Opening Start, Search or the notification centre is also expected to count as selecting another window and to fade all marks.
    - Each turn reports the live pinned-mark count to the model (`Pinned annotations currently on screen`), so follow-ups immediately know when scrolled or window-switched marks are gone.
    - *Known limitations:* Arrow keys, `Space`, `Home`, and `End` are intentionally ignored so normal typing is unaffected; following a link without scrolling leaves marks until cleared or scrolled; native scroll events from a child pane fade all marks in that top-level window; custom scrollbars without Win32/UIA scrollbar exposure fall back to drag-only detection so right/bottom edge buttons never dismiss marks.
  - Dismiss manually anytime via the floating `AnnotationDismissBar` or `Ctrl+Shift+C`. Press `Ctrl+Alt+S` to lasso a specific screen area.
- **Chromeless, paper-adaptive WebView2 artifacts (`render_artifact`):** Hosts interactive HTML/CSS/SVG/Canvas/JS visualizations via DirectComposition `WebView2CompositionControl` (`AllowsTransparency="True"`) inside an opaque-origin `<iframe sandbox="allow-scripts" srcdoc>` with strict CSP, WebRTC blocking, and zero external internet access. Defaults to `appearance: "margin"` and `theme: "auto"` — sampling the median background color behind the placement rect so overlays blend seamlessly into white PDFs or dark IDEs with hover-only controls (`⠿` drag, `⬇` save, `📌` pin, `✕` close), plus optional `floating` glass card and compact `window` modes.
- **Bundled offline KaTeX & theme-aware `NavChart` + Save as HTML:** Ships MIT-licensed KaTeX v0.16.11 (CSS/JS + 20 WOFF2 math fonts) and `nav-chart.js` (auto light/dark SVG line/bar/scatter charts) locally over a locked-down `https://navigator.local` virtual host. Click **Save (`⬇`)** to export a self-contained, sandboxed standalone `.html` file with all vendor assets and fonts inlined.
- **Safe click-triggered widget bridge (`WidgetBridgePolicy`):** Interactive widget buttons can call `NavigatorBridge.copyText(text)` (trailing newlines stripped, 16 KB cap, capture-excluded confirmation dialog for multi-line text, 60-char toast preview) or `NavigatorBridge.pulseHighlight(...)` (strictly clamped to the anchored window and tagged with `[WidgetTitle]`). Direct keystroke injection from widgets is intentionally excluded.

### 5. Zero-Token Screen Watchers & Reusable Voice Routines
- **Ambient screen watchers (`ScreenWatcherService`):** Ask Navigator to monitor a build, terminal, or lassoed region (`watch_screen`, `change` or `settle` mode). Polls via occlusion-proof Win32 `PrintWindow` on a single shared timer at **0 API tokens while idle**, skips minimized/cloaked/DRM frames, filters blinking carets, auto-pauses on Windows lock/session switch (and pauses when session/daily spend limits are hit, re-checking if limits are raised), and rate-limits optional 1-turn **tool-less** AI condition checks (`WatcherVerifyModel`, default Haiku) to at most 1 call/minute before firing a desktop toast and chime.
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

The sample shows the keys that are changed most often. `SkydiveWin/appsettings.json` holds the full set.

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

Only one copy of Navigator runs in each Windows sign-in session; starting it again brings the running copy forward and exits. `Navigator.exe --verify-live` runs a dry run against the live API with the configured key, so it uses tokens. Because of the single-copy rule, it does not run while Navigator is already open.

---

## Keyboard Shortcuts & Controls

| Shortcut | Action |
|---|---|
| **Hold `Right Alt`** (or click/hold Mic) | Push-to-Talk voice input (+ Point & Ask cursor capture) |
| **`Ctrl+Alt+Space`** | Show / hide Navigator floating bar to system tray |
| **`Ctrl+Alt+S`** | Lasso a screen area for focused questions, annotations, or watchers |
| **`Ctrl+Shift+C`** | Dismiss pinned highlights and open interactive widgets |
| **`Ctrl+Shift+Y` / `Ctrl+Shift+N`** | Approve / Deny an active safety confirmation card |
| **`Esc`** (in prompt box, when idle) | Clear typed prompt text (or click inline `×`) |
| **`Esc` × 2** or **`Ctrl+Shift+Esc`** | Global kill-switch — cancels streaming, tools, voice, or open dialogs immediately |

The first four rows are defaults and can be changed in Settings. Push-to-talk is a single key chosen from a list. The other three must include `Ctrl`, `Alt` or `Win`, and they cannot use `Esc`, `Ctrl+Shift` with `Y` or `N`, or the push-to-talk key. The approval and kill-switch shortcuts are fixed.

---

## Project Layout

```text
navigator/
├── docs/
│   └── IMPLEMENTATION_PLAN.md           # 5-phase roadmap, pricing table, experiment findings & limits
├── scripts/
│   └── install-local.ps1                # Self-contained win-x64 publish, shortcuts & -Verify check
├── REVIEW_NOTES.md                      # Shared handoff notes and review log for agents and reviewers
├── SkydiveWin.sln
├── SkydiveWin/
│   ├── SkydiveWin.csproj
│   ├── app.manifest                     # PerMonitorV2 DPI awareness
│   ├── appsettings.json                 # Runtime defaults & hotkeys
│   ├── Assets/vendor/                   # Bundled offline KaTeX v0.16.11 (MIT) + nav-chart.js
│   ├── App.xaml / .cs                   # Composition root & --verify-overlay / --verify-live
│   ├── MainWindow.xaml / .cs            # Layered translucent glass command bar & info popover
│   ├── SettingsWindow.xaml / .cs        # Model, run-length presets, spend limits, timeouts & hotkeys
│   ├── OverlayWindow.xaml / .cs         # Click-through WDA_EXCLUDEFROMCAPTURE annotation canvas
│   ├── AnnotationDismissBar.xaml / .cs  # Floating dismiss pill for pinned overlays & widgets
│   ├── ApprovalWindow.xaml / .cs        # Capture-excluded confirmation card (scripts & guards)
│   ├── ArtifactWidgetWindow.xaml / .cs  # Locked-down WebView2 host + Save as standalone HTML
│   ├── RegionSelectWindow.xaml / .cs    # Ctrl+Alt+S screen area lasso selector
│   ├── RoutineEditorWindow.xaml / .cs   # Capture-excluded plain-English routine review editor
│   ├── Interop/
│   │   └── NativeMethods.cs             # Win32 User32, GDI32, DWM, Shell, Raw Input, HID & PrintWindow
│   ├── Models/
│   │   ├── AgentModels.cs               # Run states, overlay accents, TTFT/tok/s/cost snapshots
│   │   ├── AnnotationModels.cs          # AnnotationSpec, SelectedScreenRegion, CursorPointContext
│   │   └── AppSettings.cs               # Settings loader, sanitization & .env resolver
│   └── Services/
│       ├── AgentController.cs           # Rolling-thread loop, guards, tools, watcher/routine hooks
│       ├── AnnotationLayout.cs          # Pure batch/shape parsing, geometry & approval-card safety
│       ├── ApprovalCardText.cs          # Shared plain-English approval card formatting
│       ├── ArtifactHtmlSandbox.cs       # Sandbox iframe shell, CSP, vendor allowlist, HTML export
│       ├── ArtifactWidgetManager.cs     # UI-thread WebView2 lifecycle, anchoring, click evasion, bridge
│       ├── ClaudeAgentClient.cs         # Streaming SSE /v1/messages client + tool-less watcher check
│       ├── CommandSurfacePolicy.cs      # Terminal, Run dialog & elevated window approval rules
│       ├── ConsequentialClickPolicy.cs  # Pay/delete/permission/submit button approval rules
│       ├── EgressPolicy.cs              # Post-local-read egress approval rules
│       ├── InputService.cs              # Win32 SendInput glide, clicks, chunked Unicode typing
│       ├── KillSwitchService.cs         # WH_KEYBOARD_LL kill-switch, PTT, approvals & Page keys
│       ├── LocalFastPathService.cs      # Zero-token exact-match local media/volume fast path
│       ├── ModelEscalationTracker.cs    # Opt-in escalation trigger & thinking-free handoff policy
│       ├── ModelPricing.cs              # Canonical model-ID price table, >100k tiering & unknown cap
│       ├── ModifierKeyRelease.cs        # Safe modifier-key release before injected input
│       ├── OverlayApprovalService.cs    # Coordinates ApprovalWindow, overlay hiding & chord approval
│       ├── PowerShellSafety.cs          # AST validator, FileSystem read proxies, safe Recycle Bin
│       ├── ProtectedFilePolicy.cs       # Blocks agent edits to user-settings.json & usage-ledger.jsonl
│       ├── RoutineService.cs            # Schema-validated plain-English routine store & matcher
│       ├── ScreenCaptureService.cs      # Aspect-safe <=1.12MP capture, Smart Zoom, drift guard
│       ├── ScreenWatcherService.cs      # Shared-timer PrintWindow watcher & 1/min AI check gate
│       ├── ScrollDismissTracker.cs      # Dedicated WH_MOUSE_LL + Raw Input PTP & window-switch fade
│       ├── SendGuardPolicy.cs           # Messaging app detection & send action gating
│       ├── SensitiveFieldPolicy.cs      # Password & payment field refusal rules
│       ├── SettingsFormState.cs         # Pure Settings window validation & persistence mapping
│       ├── SingleInstanceGuard.cs       # Named mutex + foreground restore for single app instance
│       ├── SpendLimitTracker.cs         # Per-request, session & UTC-daily spend enforcement
│       ├── TrayIconService.cs           # Win32 Shell_NotifyIcon, WM_HOTKEY, Settings & Routines menu
│       ├── TrustBoundary.cs             # User-request marker & content-separation rewriting
│       ├── TurnCostEstimator.cs         # Ledger-backed per-turn cost estimates for run presets
│       ├── UiAutomationService.cs       # Snapshot-versioned UIA extractor & live focus checks
│       ├── UsageLedger.cs               # Append-only JSONL usage ledger (%LocalAppData%\Navigator\)
│       ├── UserFacingFormatter.cs       # Plain-English error, hotkey & activity formatting
│       ├── UserSettingsStore.cs         # Layered user-settings.json loader, live reload & saver
│       ├── VoiceService.cs              # Local NAudio + Whisper.net CUDA/Vulkan/CPU speech recognition
│       ├── VulkanDeviceSelector.cs      # Prefers discrete GPU over integrated graphics for Vulkan voice
│       ├── WidgetBridgePolicy.cs        # Bridge schema validator, rate limiter, anchor clamping
│       ├── WindowAnchorTracker.cs       # Shared owner-keyed WinEvent anchor, scroll & foreground tracker
│       ├── WindowFocusService.cs        # Reliable window restore & foreground focus verification
│       ├── WindowProbe.cs               # Live window process, class, elevation & self-PID probing
│       └── I*.cs                        # Service interfaces (IAgentController, IOverlayPresenter, etc.)
└── SkydiveWin.Tests/                    # Headless xUnit unit tests
```
