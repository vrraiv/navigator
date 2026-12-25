# Navigator

Navigator is a native Windows desktop agent prototype built on .NET 8 and Windows Presentation Foundation (WPF), modelled after OpenAI's Skydive. The program watches the primary display, draws click-through visual annotations directly over active applications, and executes mouse and keyboard actions through the Anthropic Claude Messages API.

## How the agent loop works

Each task runs as a bounded perception-and-action loop between the Windows desktop and `/v1/messages`. Rather than relying on screen pixels alone, Navigator pairs a downscaled screenshot with structured accessibility metadata from the active window so that coordinate selection stays grounded in visible controls.

1. **Screen capture and coordinate mapping:** `ScreenCaptureService` captures the primary monitor through Win32 GDI halftone stretching into a 1280×720 JPEG at quality 75, tracks the physical-to-model scale factors under `PerMonitorV2` DPI awareness, and computes a pixel-difference ratio across consecutive frames to detect whether the user interface has settled.
2. **Foreground accessibility context:** `UiAutomationService` walks the active external window with Windows UI Automation (UIA) and extracts up to 60 visible interactive controls – buttons, text inputs, tabs, combo boxes and menu items – with their bounding rectangles projected into the same 1280×720 coordinate space as the screenshot.
3. **Cached tool calling:** `ClaudeAgentClient` sends the current screenshot, the pruned UIA JSON snapshot and recent turn history to Claude with native tool definitions (`click`, `double_click`, `right_click`, `type_text`, `press_key`, `scroll`, `draw_annotation`, `wait` and `done`). Ephemeral prompt caching is enabled on both the system prompt and the tool catalogue so that repeated turns reuse cached prefix tokens.
4. **Click-through preview and input injection:** Before an action runs, `OverlayWindow` draws an animated target ring or labelled bounding box at the physical screen coordinates for 300 milliseconds. Unless Dry Run mode is active, `InputService` then dispatches the mouse or keyboard event through Win32 `SendInput` and waits for frame differences to fall below the settle threshold before starting the next turn.

Two Win32 window attributes keep the agent from interfering with the desktop it observes. First, `OverlayWindow` applies `WS_EX_LAYERED`, `WS_EX_TRANSPARENT`, `WS_EX_TOOLWINDOW` and `WS_EX_NOACTIVATE`, which allows mouse clicks to pass straight through the canvas without stealing focus. Second, both `MainWindow` and `OverlayWindow` set `WDA_EXCLUDEFROMCAPTURE` through `SetWindowDisplayAffinity` so that neither the floating control bar nor the overlay annotations appear in screenshots sent to the model.

## Configuration and prerequisites

Building and running the solution requires Windows 10 (version 2004 or later) or Windows 11, the .NET 8 Windows Desktop SDK (`net8.0-windows`), and an Anthropic API key. Navigator resolves `ANTHROPIC_API_KEY` from the process environment, from a `.env` file in the repository root, or from user and machine environment variables:

```powershell
$env:ANTHROPIC_API_KEY = "sk-ant-..."
```

Runtime defaults live in `SkydiveWin/appsettings.json` and can be adjusted without recompiling:

```json
{
  "Model": "claude-haiku-5-5",
  "MaxTurns": 20,
  "MaxCostUsd": 1.00,
  "OverlayPreviewDelayMs": 300,
  "SettleDelayMs": 350,
  "MaxUiElements": 60,
  "JpegQuality": 75
}
```

## Building and running

From the `navigator` folder, build and launch the `SkydiveWin` solution with the .NET 8 CLI:

```powershell
dotnet build SkydiveWin.sln -c Release
dotnet run --project SkydiveWin -c Release
```

On machines where `C:\Program Files\dotnet` contains only the base runtime host and the .NET 8 SDK is installed under the user profile, invoke the user-local SDK binary directly:

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dotnet build SkydiveWin.sln -c Release
& $dotnet run --project SkydiveWin -c Release
```

## Controls and safety

The floating control bar stays on top of other windows while remaining hidden from screen captures. Checking `Dry Run (Overlay Only)` runs the full vision and tool-calling loop against Claude and draws every target highlight on the transparent overlay without injecting mouse clicks or keystrokes into Windows.

A global low-level keyboard hook (`WH_KEYBOARD_LL`) in `KillSwitchService` remains active whenever the application is open. Pressing `Ctrl+Shift+Esc` or double-tapping `Esc` within 450 milliseconds cancels the active `CancellationTokenSource`, halts pending `SendInput` sequences while releasing any held modifier keys, and clears all annotations from the overlay.

## Project layout

```text
navigator/
├── SkydiveWin.sln
└── SkydiveWin/
    ├── SkydiveWin.csproj
    ├── app.manifest                  # PerMonitorV2 DPI awareness
    ├── appsettings.json              # Model, MaxTurns, MaxCostUsd, timing defaults
    ├── App.xaml / App.xaml.cs        # Composition root and CLI verification modes
    ├── MainWindow.xaml / .cs         # Capture-excluded floating command bar
    ├── OverlayWindow.xaml / .cs      # Full-screen click-through annotation layer
    ├── Interop/
    │   └── NativeMethods.cs          # Win32 User32, GDI32 and DWM P/Invoke bindings
    ├── Models/
    │   ├── AgentModels.cs            # Run state, overlay accents and token counters
    │   └── AppSettings.cs            # Environment, .env and JSON settings loader
    └── Services/
        ├── AgentController.cs        # Turn orchestration, cost guard and Dry Run mode
        ├── ClaudeAgentClient.cs      # Anthropic /v1/messages client with prompt caching
        ├── IAgentController.cs       # Controller contract for the UI layer
        ├── InputService.cs           # Win32 SendInput mouse, Unicode and chord dispatch
        ├── KillSwitchService.cs      # Global Ctrl+Shift+Esc and double-Esc hook
        ├── ScreenCaptureService.cs   # 1280x720 GDI capture, DPI scaling and pixel diff
        └── UiAutomationService.cs    # Pruned foreground interactive UIA extractor
```
