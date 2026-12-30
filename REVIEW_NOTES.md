# Review Notes

Shared between Claude Code and Antigravity sessions. Append entries; never rewrite another entry except to change its status tag. Statuses: [open] [fixed] [disputed] [wontfix].

This file has two parts. The Handoff section summarizes where the project stands, and it is the one part that is rewritten in place. The Review log below it records every review pass, and it is append-only.

## How to use this file

- **Starting a session:** Read the Handoff section, then the last few entries of the Review log. `README.md` describes what the app does and its known limits. `docs/IMPLEMENTATION_PLAN.md` holds the five-phase plan and the result of the scroll-following experiment.
- **After a review pass:** Append one entry to the Review log. The heading is `### <YYYY-MM-DD HH:MM> · <model> · <session or conversation id>`, followed by a `Scope:` line and bullets such as ``- [open] `path/file.cs:42` (high): <finding>``. The heading names the model, as the session reports it. An agent that is not permitted to state its model writes its agent name, and the owner may fill the model in.
- **When a finding is settled:** Change its status tag where it stands and leave its wording alone. A new entry says what settled it.
- **When the state of the project changes:** Update the Handoff section in the same pull request.
- **How a change to this file reaches `main`:** Through a pull request, and in the same one as the work it describes where there is one. Two branches that both append at the end will conflict on merge, and the later one keeps both entries in date order.
- **What stays out:** This repository is public. The file holds no keys, no personal details and nothing read from a user's screen.

"Neon" in the entries is the owner's name for the Antigravity agent.

## Handoff

Written on December 30, 2026, against `main` at `a7651fa`.

### State of the work

All five phases of `docs/IMPLEMENTATION_PLAN.md` are merged: accurate cost with the usage ledger, the settings file with spend limits, the Settings window, several marks in one call, and the new shapes with fade on scroll and window switch. Pull requests 1 to 19 are merged and CI passes on `main`. This file and the matching README corrections arrived in the pull request after them. The owner's practical acceptance testing is the next step, and it is expected to produce follow-up work.

### How work is done here

- **Roles:** The owner decides open questions, runs the live checks that need a person, and merges. One agent implements and another reviews. Through the five phases, Antigravity implemented and Claude Code reviewed.
- **One pull request per change, against `main`:** Each one merges before the next branches, and merges use a merge commit. Earlier pull requests were stacked, and every fix then had to be merged forward by hand through the rest of the stack.
- **CI passes on the pull request itself:** It runs on Windows, for pull requests that target `main` and for pushes to `main`.
- **Tests never read the real desktop:** Every `AgentController` built in a test takes a stand-in `IWindowProbe`. Tests that used the default probe passed locally and failed on the build server, where a console window is in front.
- **Live checks are named in the pull request and reported on it before merge:** `scripts/install-local.ps1 -Verify` runs the built-in overlay check. The approval and stop shortcuts ignore simulated key presses, so those checks need a person at the keyboard.
- **Review findings are posted on the pull request and logged here.**
- **Building locally:** The .NET SDK may be installed only under `%LocalAppData%\Microsoft\dotnet`. The install script finds it there; for `dotnet test`, `DOTNET_ROOT` has to point at that folder.

### Measurements worth keeping

- **Cost on Haiku 5.5:** About 0.0016 US dollars a turn, from 100 turns in the ledger for December 28, 2026. Cache writes were 76 per cent of that cost. The largest prompt was 60,542 tokens, so no request reached the tier above 100,000.
- **Ledger against the Console:** Sonnet 5.6 matched to the token and to the cent for that day. Haiku 5.5 could not be compared cleanly, because the Console's day included turns from before the ledger existed.
- **Several marks in one call:** One "explain this page" request went from 4 turns for 3 highlights to 2 turns for 8 or 9.

### Open items

There are 27 items marked [open] in the log. They are grouped here, and each carries the date of the entry that has the detail.

#### Waiting on a person

- Physical `Ctrl+Shift+Y` in a VS Code terminal since the wait-for-release fix (2026-12-27 20:31).
- The Haiku 5.5 price row against the Console on a day with no turns from before the ledger (2026-12-28 17:19).
- GPU transcription after the CUDA package change (2026-12-26 21:41).
- Confirmation that the five removed send-guard tests lost nothing (2026-12-27 11:01).

#### Not yet observed or measured

- The cost of the focus read before each key press (2026-12-27 10:09 and 10:44).
- Whether the model holds back `Enter` in a search box when the request implies submitting (2026-12-27 21:49).
- Whether the model follows the request-and-content rule, which no test can show (2026-12-27 09:03).

#### Known limits, all stated in `README.md`

- The terminal guard does not cover Start search, the Explorer address bar, clipboard history or an unlisted terminal (2026-12-27 09:03).
- The consequential-click check uses English labels and misses Run, Install and a key press in place of a click (2026-12-27 09:54).
- In a browser, a button that appears after the turn began is not caught by the label check (2026-12-27 16:49).
- An approval card can sit under the Quick Settings panel (2026-12-27 16:49).
- Opening Start, Search or the notification centre is expected to fade all marks; this has not been checked live (2026-12-30 01:30).
- `user-settings.json` and `usage-ledger.jsonl` are matched by bare name, and the single-copy rule is per sign-in session (2026-12-28 16:24).
- The handoff banner leaves the window title out for eight named browsers only (2026-12-28 14:03).
- The text check for approval imitation compares pairs of marks within one call (2026-12-28 21:50).
- The model's reason text and its `done` summary reach the status line and toast without that check (2026-12-28 21:34).
- Marks on a minimized window are expected to fade when focus moves to another app; this comes from reading the code and has not been checked live.

#### Code follow-ups

- `ScreenScaleMap.ComputeTargetDimensions` is unused and untested (2026-12-27 11:01).
- Two older tests in `Phase3Tests` and `Phase4Tests` build a controller with the default window probe (2026-12-27 17:05).
- `UsageLedger_BackgroundRetryFlushesWithoutBlockingCaller` depends on timing (2026-12-28 13:05).
- A rejected hand-edited shortcut is replaced without a warning (2026-12-28 21:01).
- The Settings window stays hidden after a handoff until the gear is clicked (2026-12-28 21:01).
- Escalation is still offered when either model is not in the price table (2026-12-28 21:01).
- `ScrollDismissTracker.SetActive` can hold the UI thread for up to 1.5 seconds when a hook thread is slow to exit (2026-12-29 21:21).
- 269 of 433 test rows were not exercised by the deliberate breaks; a mutation-testing tool would show which of them matter (2026-12-27 11:01).
- The live smoke harness does not yet drive an approval from end to end, and the implementation-detail assertions in the Phase test files were not trimmed (2026-12-27 11:01).
- Whether `clear_tool_uses` at 30,000 tokens is forcing frequent cache writes has not been looked at (2026-12-28 17:01).

### Candidates for next work

The plan's own list for after Phase 5: a click-through drawing layer that accepts restricted SVG, formatted text and maths in notes, saving an annotated screenshot, a tool that reads a window's text directly, a tool that opens an app or link, watchers that start a routine, more than one monitor, and spoken replies.

Two further candidates came out of the reviews. First, fading a mark when the pixels under it change would cover every way content can move, including following a link, which the scroll detection does not catch. Second, the cache-write share of cost suggests looking at how often the conversation is trimmed.

Supporting other model providers alongside Anthropic is another candidate, so that the assistant is not tied to one streaming vision and tool-use API. Streaming agent turns and single-turn watcher checks need a shared client interface backed by one tool catalogue, translated into each provider's schema format. The rolling conversation also needs a provider-neutral turn format that keeps opaque per-turn state for reasoning or signature blocks, falling back to a plain-text handoff when switching providers mid-thread. For providers that rely on automatic prefix caching rather than server-side tool-result clearing, older screenshots and UI snapshots would be trimmed in periodic steps so that the prompt prefix stays stable between trims. Settings, the price table and the usage ledger would add per-provider API keys, effort mapping, and accounting for cached and reasoning tokens. Where a model returns normalized grid positions rather than capture pixels, its client adapter would scale coordinates before actions or annotations run.

## Review log

### 2026-12-26 10:06 · Gemini Carbon (High) · agy conversation 94796521-78a6-476d-9cde-f34b0bb253b3
Scope: Root-cause diagnosis of dynamic browser misclicks (Gmail Compose in Chrome) across `ScreenCaptureService.cs`, `UiAutomationService.cs`, `AgentController.cs`, and `ClaudeAgentClient.cs`
- [fixed] `SkydiveWin/Services/AgentController.cs:345-395` (high): 2-4s gap between turn screenshot capture and `SendInput` click execution with no click-time target drift or occlusion re-validation; popups mounting/shifting mid-turn cause clicks to land on underlying elements.
- [fixed] `SkydiveWin/Services/UiAutomationService.cs:55,387-445` (high): Top-down BFS stops at 60 elements / 750 visited nodes, so Chrome browser chrome, left nav, and top inbox rows exhaust the budget before reaching DOM-tail modals like Gmail Compose (`To`, `Subject`, `Message Body`).
- [fixed] `SkydiveWin/Services/AgentController.cs:466-515` (high): `type_text(x, y, text)` clicks stale coordinates and immediately types without verifying that keyboard focus actually moved to the intended input field (causing Subject text to be typed repeatedly into `To` when an autocomplete dropdown covers `Subject`).

### 2026-12-26 10:08 · Claude Fable 5.2 · claude-code agent fable-click-accuracy (a971abac9b175a645)
Scope: Architectural pressure-test and refinements for standalone Options 1-3 (drift guard, UIA element-ID grounding, and high-res/crop-zoom vision)
- [fixed] `SkydiveWin/Services/ScreenCaptureService.cs:67-68` (high): `1536x864` (1.33 MP) exceeds Anthropic's ~1.15 MP single-image pixel budget (even though 1536 < 1568 long-edge), risking silent ~7% server-side rescaling drift; derive capture dimensions dynamically from monitor aspect ratio under both `<=1568px` long edge and `<=1.12 MP` area (e.g., ~`1408x792` or `1440x810` for 16:9).
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs:88-96` (medium): Set `tool_choice: {"type": "auto", "disable_parallel_tool_use": true}` so the model emits one action per observation frame; if multiple tool calls ever arrive and later ones are skipped on UI mutation, still emit `is_error: true` `tool_result` blocks for every `tool_use_id`.
- [fixed] `SkydiveWin/Services/ScreenCaptureService.cs:130-188` (high): Naive small-patch pixel diffs suffer two errors: (1) false positives from 1-2px blinking text carets, and (2) white-on-white false negatives inside empty inputs when a white modal shifts 30px vertically. Diff native-resolution frames, filter <=3px-wide caret columns, expand low-texture patches until structural edges/borders are included, and check HWND geometry + UIA `ElementFromPoint` hit-test before pixel diffing.
- [fixed] `SkydiveWin/Services/UiAutomationService.cs:340-445` (high): Replace top-down `System.Windows.Automation` BFS with timeout-bounded COM UIA (or MTA worker with `AriaRole` + `CacheRequest`), lazy-wake `Chrome_RenderWidgetHostHWND` via `OBJID_CLIENT`, and collect via seeded scopes: (1) `FocusedElement` -> enclosing `dialog`/`listbox`/`menu` ancestor, (2) `ElementFromPoint` coarse grid over foreground window (O(1), topmost/non-occluded only), and (3) reverse sibling order (`LastChild`/`PreviousSibling`) under Document so portals/modals at end of `<body>` are indexed first.
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs:156-168` (high): Remove coordinate-based `type_text(x, y, text)` contract. Introduce snapshot-versioned `click_element(element_id, snapshot_id)` and `type_into_element(element_id, snapshot_id, text, commit)` (live click-time `BoundingRectangle` + `ElementFromPoint` occlusion check + <=500ms focus poll accepting `aria-activedescendant` combobox options; zero keystrokes sent on focus mismatch), keep `type_text(text, expected_focus)` coordinate-free, and add 1:1 native-pixel `zoom` / two-stage confirmation for ungrounded `click_point` calls.

### 2026-12-26 10:45 · Gemini Carbon (High) · agy conversation 94796521-78a6-476d-9cde-f34b0bb253b3
Scope: Implementation of Options 1-3 + Fable refinements + token-saving stale UIA snapshot/zoom pruning
- Implemented aspect-ratio-adaptive `<=1.12 MP` / `<=1456px` capture + native BGRA retention + 1:1 native `zoom` crop with outer 24px margin coordinate rulers + caret-filtered texture-aware drift guard + 3-sample UI settle + disconnected-RDP/lock detection in `SkydiveWin/Services/ScreenCaptureService.cs`.
- Implemented dedicated-MTA UIA extraction with `Chrome_RenderWidgetHostHWND` `OBJID_CLIENT` waking, snapshot-versioned `TrackedUiElement` registry, 3 seeded scopes (focused popup, reverse-sibling Document portals, 7x5 `FromPoint` grid), live click-time bounds + occlusion guard, and 520ms focus verification in `SkydiveWin/Services/UiAutomationService.cs`.
- Implemented `click_element`, `type_into_element`, coordinate-free `type_text`, Smart Zoom `click_point` & `zoom`, `disable_parallel_tool_use: true`, stale `[UIA_SNAPSHOT #...]` & zoom-image history pruning, user mouse-movement interference guard, and UIPI elevation detection in `SkydiveWin/Services/ClaudeAgentClient.cs` and `SkydiveWin/Services/AgentController.cs`.


### 2026-12-26 11:09 · Claude Fable 5.2 · claude session 486b66f1-42da-4535-afe5-e668b3c68250
Scope: Post-implementation line-by-line review of `ScreenCaptureService.cs`, `UiAutomationService.cs`, `AgentController.cs`, `ClaudeAgentClient.cs`, `InputService.cs`, `NativeMethods.cs`, `AppSettings.cs`, and `App.xaml.cs`
- [fixed] `SkydiveWin/Services/UiAutomationService.cs:192-255,615` (high): Abandoned timed-out extraction workers could later overwrite `_currentElements`, and `ResolveLiveElementForActionAsync` did not check `tracked.SnapshotId == snapshotId`. Fixed by single snapshotId allocation, linked timeout cancellation, clearing on fallback, and generation-checked map swaps + resolve validation.
- [fixed] `SkydiveWin/Services/UiAutomationService.cs:803-825` (high): Spatial focus fallback divided overlap by `min(area(T), area(F))` and allowed `IsKeyboardFocusable`, causing a large enclosing `Document` or `Dialog` container to pass focus verification for `"Subject"`. Fixed by requiring strict `IsEditable`, bounding `focusArea <= 3.2 * targetArea` and height cap, and IoU >= 0.30.
- [fixed] `SkydiveWin/Services/AgentController.cs:1116-1128` (high): `VerifyTargetWindowUnchanged` blocked valid `click_point` calls on the Taskbar/second app while allowing clicks onto Navigator's own topmost capture-excluded `MainWindow`. Fixed by snapshotting visible top-level Z-order per turn, auto-evading `MainWindow` when overlapping target coordinates, and blocking self-PID hits.
- [fixed] `SkydiveWin/Services/AgentController.cs:658-682` & `UiAutomationService.cs:1566` (high): `type_text` failed open when `liveFocus` timed out to `null` and failed closed on Word / Windows Terminal / RichEdit. Fixed by failing closed unless on a raw console class without `expected_focus`, and recognizing `_WwG`, `RichEdit*`, `Scintilla`, `TermControl`, and `ConsoleWindowClass` in `IsControlEditable`.
- [fixed] `SkydiveWin/Services/ScreenCaptureService.cs:251,567-630` (medium): Area-relative `1.8%` drift threshold diluted 1px border shifts inside expanded `440x300` white-on-white patches (`1.33% < 1.8%`), and stride-2 edge counting missed odd-row 1px borders. Fixed by full 1px-stride `CountEdgePixelsFullLattice`, patch-only GDI capture off the UI thread, and structure-normalized drift (`changed / max(240, 2 * edgePixels) > 0.24` with `changed >= 260`).
- [fixed] `SkydiveWin/Services/AgentController.cs:781-847` (medium): Animated regions (spinners/video) could livelock Smart Zoom + drift abort, and zoom confirmations did not diff against the zoom-time frame. Fixed by binding `ZoomFrame` in `ActiveZoomRegion`, skipping Smart Zoom when `Scale <= 1.05`, and allowing pure ongoing-motion clicks through on retry when structural layout drift from baseline is <= 1.8%.
- [fixed] `SkydiveWin/Services/UiAutomationService.cs:785,933,1360,1493` (medium): Replaced English/ARIA string substring checks (`Contains("menu")` matching `"menu item"`, `"combobox"` vs `"combo box"`) with `ControlType.Id` checks first plus exact role tokens, two-pass portal-first `WalkDocumentReversePortalsFirst`, post-wake stopwatch budgeting, and 30px zoom margins for 4-digit portrait coordinates.

### 2026-12-26 21:30 · Claude Opus 5.6 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Local binary install and launch test of `257a09e` via `scripts/install-local.ps1 -Verify`
- [fixed] `scripts/install-local.ps1:65` (high): Uses bare `dotnet` and `--no-self-contained`. Where the .NET 8 SDK/Desktop Runtime is only under `%LocalAppData%\Microsoft\dotnet`, publish finds no SDK, and the shortcut-launched exe fails with "You must install or update .NET" (event 1023, no `Microsoft.WindowsDesktop.App`). A `--self-contained true` publish launches correctly.
- [fixed] `SkydiveWin/ArtifactWidgetWindow.xaml:171` (medium): `WebView2CompositionControl` throws an uncaught `COMException 0x8876086A` (D3DERR_NOTAVAILABLE) from its `Loaded` handler when no D3D9 device is available, killing the process. Seen twice with `--verify-overlay` in a disconnected RDP session; not yet tested on an attached display.

### 2026-12-26 21:41 · Claude Opus 5.6 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Fix for the two 21:30 findings, on branch `robust-local-install` (https://github.com/vrraiv/navigator/pull/1). Not merged.
- [fixed] `SkydiveWin/Interop/Direct3D9Probe.cs` (medium): Confirmed to return 0x8876086A in a disconnected session, but not yet seen returning "available" on an active display. Needs `install-local.ps1 -Verify` with `LiveWebView2ArtifactSmokeOk=True` before merge.
- [open] `SkydiveWin/SkydiveWin.csproj` (low): CUDA metapackages replaced by their `.Windows` packages. GPU transcription not re-tested.

### 2026-12-26 22:11 · Claude Opus 5.6 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Voice GPU selection, on branch `vulkan-gpu-index` (https://github.com/vrraiv/navigator/pull/2). Not merged.
- [fixed] `SkydiveWin/Services/VoiceService.cs` (medium): Vulkan voice always used `GpuDevice = 0`, which can be the integrated GPU on a hybrid laptop. Fixed on the branch by `VulkanDeviceSelector`; needs one voice request on the RTX 3060 laptop, with the log naming the RTX 3060, before merge.

### 2026-12-27 09:03 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Prompt-injection safeguards, part 1 of 2, on branch `injection-guards` (https://github.com/vrraiv/navigator/pull/3). Not merged.
- [fixed] `SkydiveWin/Services/AgentController.cs` (high): Approval gate for typed text, keys and clicks that target a terminal, the Run dialog or an administrator window. Deny and refusal paths are unit-tested; the approve path has never run on a real desktop. Needs the six checks in the PR description before merge.
- [open] `SkydiveWin/Services/CommandSurfacePolicy.cs` (medium): Not covered: Start search, the Explorer address bar, unlisted terminals, clipboard history. Editor terminal panes rely on an unverified focused-name heuristic.
- [open] `SkydiveWin/Services/ClaudeAgentClient.cs` (medium): New "Who gives you instructions" rule and separate `USER REQUEST:` block. No test can show that the model obeys it.
- [fixed] (medium) Part 2 not started: ask before data leaves after a file read, wider send guard, password and payment fields, confirm `recycle_files`.

### 2026-12-27 09:23 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Response to the Antigravity review of https://github.com/vrraiv/navigator/pull/3 at `2cd0fd9`; fixes in `e1b2742`.
- [fixed] `SkydiveWin/Services/WindowProbe.cs` (medium): Unreadable process name or elevation now marks the window unidentified, which asks. Could not reproduce the unreadable case on the desktop (0 of 13 processes).
- [fixed] `SkydiveWin/Services/AgentController.cs` (medium): `type_into_element` pre-click probe now runs inside the evasion scope.
- [fixed] `SkydiveWin/Services/CommandSurfacePolicy.cs` (low): Right-click on an editor terminal pane is gated; wider name match inside editors.
- [disputed] `SkydiveWin/Services/CommandSurfacePolicy.cs` (low): Kept the "starts with terminal" match outside editors, because it covers web shells in a browser. Accepts an occasional extra card.
- [fixed] (high) The six active-display checks in the PR description have not been run on either machine. The approve path is still unobserved.

### 2026-12-27 09:54 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Prompt-injection safeguards, part 2 of 2, on branch `injection-guards-2` (draft https://github.com/vrraiv/navigator/pull/4, stacked on PR 3). Not merged.
- [fixed] (high) Must not merge before PR 3; retarget to `main` afterwards. CI does not run until then. This branch restructured PR 3's approval helper into `RequestWindowApprovalAsync`, so any fix from PR 3's live check must be carried over.
- [fixed] `SkydiveWin/Services/SensitiveFieldPolicy.cs` (medium): Password and card fields are refused. The UIA password flag is verified for WPF only, not Chromium.
- [fixed] `SkydiveWin/Services/AgentController.cs` (medium): After a file read, one approval covers the same window for the rest of the request. Owner to decide between this and a card for every typed action.
- [open] `SkydiveWin/Services/ConsequentialClickPolicy.cs` (low): English labels from the app; "Accept all" on cookie banners will show a card. Not covered: Run, Install, Enter or Delete key in place of a click.
- [fixed] (high) No approve path of any new card has run on a real desktop. Five checks are listed in the PR description.

### 2026-12-27 10:09 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Polish pass on what the user sees in PR 3 (`780a945`) and PR 4 (`4be1ba3`), plus the response to the Antigravity review of PR 4 at `25d3593`.
- [fixed] (medium) Status read "Typing" or "Working..." while an approval card waited. Added a "Needs your OK" state that every card sets and restores through `AskUserAsync`; it also applies to the older script, send and model-switch cards.
- [fixed] (medium) Cards showed program file names and screen coordinates. Now plain names via `UserFacingFormatter.FormatAppName`; scenario tests check every card and status line.
- [fixed] (medium) Refusals and outcomes were silent. Status lines now say what happened, including skipped password fields and timeouts.
- [fixed] PR 4 review findings 1 to 4 (sensitive field before send guard; one card per key press; Send seen only by the hit test; folder detection on the resolved path). Approval scope after a file read is now window plus title, as the owner chose.
- [fixed] (low) Could not render the cards to an image in a disconnected session; wording was read from the captured requests, layout is unseen.
- [fixed] (low) Wording that predates these PRs still shows technical detail: the send guard's card and status line (`chrome tab "..."`, click coordinates), HUD lines such as `left-click: X` and `Key: Ctrl+L`, and the badge text "Reported as (not) reversible". Left unchanged pending the owner's call.
- [open] (low) `press_key` reads the focused field before each text-entering key; cost not measured on a real desktop.

### 2026-12-27 10:44 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Plain wording for older cards and on-screen labels, on branch `plain-wording` (draft https://github.com/vrraiv/navigator/pull/5, stacked on PR 4). Also PR 4 follow-ups at `10758a7`.
- [fixed] (high) Merge order is PR 3, PR 4, then PR 5. CI does not run on PR 4 or PR 5 until each is retargeted to `main`. A fix from PR 3's live check has two branches to merge through.
- [fixed] `SkydiveWin/Services/AgentController.cs` (medium, PR 4): `press_key` showed the key before the sensitive-field check, and a Dry Run of `type_text` could log the text. Both checks now run first.
- [fixed] `SkydiveWin/Services/AgentController.cs` (low, PR 4, Antigravity second pass): one focus read per key press, shared by both checks; also covers keys in a web shell inside a browser.
- [fixed] (medium, PR 5) Send card, script card and on-screen labels rewritten in plain words; model-facing notes are byte-identical. A click with no label no longer shows the tool name and position.
- [fixed] (medium, PR 5) Layout is unseen: no card or label has been rendered. Needs one screenshot of the on-screen label and one of a send card.
- [open] (low) The focus read in `press_key` now applies to most key presses; cost on a real desktop is unmeasured.

### 2026-12-27 11:01 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Test-suite review by breaking 35 safeguards and policies on purpose and recording every failing test; tests-only branch `lean-tests` (draft https://github.com/vrraiv/navigator/pull/6, stacked on PR 5).
- [fixed] `SkydiveWin.Tests/PrepAndPhase1Tests.cs` (medium): No unit test covered `ScreenCaptureService.ComputeOptimalModelDimensions`, which sizes every screenshot; a five-row table tested `ScreenScaleMap.ComputeTargetDimensions`, which the app no longer calls. Table replaced.
- [fixed] `SkydiveWin.Tests/Phase7Tests.cs` (medium): Removing `RoutineService.ValidateAndSanitizeDraft` failed no test. Test added.
- [fixed] `SkydiveWin.Tests/PrepAndPhase1Tests.cs` (low): The first layer of the secret-path check for file queries was only covered through the second layer. Direct table added.
- [open] `SkydiveWin.Tests/Phase2Tests.cs` (low): Five older send-guard runs removed as covered by the `SendCard_` tests. Their author should confirm nothing was lost.
- [open] `SkydiveWin/Services/ScreenCaptureService.cs:65` (low): `ScreenScaleMap.ComputeTargetDimensions` is unused and now untested. Remove in an app change.
- [open] (low) 269 of 433 test rows failed under none of the breaks. Unknown, not useless: the code they cover was not among the breaks. A mutation-testing tool would settle it.
- [open] (medium) Not done from the Antigravity suggestion: dropping implementation-detail assertions in the Phase files, and the opt-in live smoke harness extending `--verify-overlay`.

### 2026-12-27 16:49 · Claude Fable 5.2 · claude session 97b719fa-9a0d-402e-88e3-332e3ed183e2
Scope: Fixes for bugs found in the Antigravity live desktop check (run at stack head `639794a`). New heads: PR 3 `123d19b`, PR 4 `c91e9d8`, PR 5 `092aa75`, PR 6 `76d8b4d`. None of these fixes has run on a real desktop.
- [fixed] `SkydiveWin/Services/OverlayApprovalService.cs` (high, PR 3): Input was sent while Ctrl+Shift were still held after a Ctrl+Shift+Y approval. Now waits up to 5 s for release, and denies with a user-facing note if they stay held. Needs a physical-chord re-check.
- [fixed] `SkydiveWin/Services/AgentController.cs` (medium, PR 3): `type_text` in a classic Command Prompt was refused before the approval card. Needs a live re-check.
- [fixed] `SkydiveWin/Services/AgentController.cs` (high, PR 4, blocking): `click_point` on "Pay $20" in real Chrome showed no card, because the live hit test returned the page. Now also checks every snapshot element at the point. Needs a live re-check.
- [fixed] (medium, PR 3) Right-click on an editor terminal pane now also uses the snapshot and the focused element; unverified live.
- [open] (medium, PR 4) In a browser, a button missing from the turn's snapshot is not covered by the click-label check, nor is a Send button only the live read would see.
- [wontfix] (low, PR 4) Recycle card opens before validation rejects protected paths. Safe; left as is because fixing it needs tests with real files.
- [open] (low) Approval card can sit under Windows Quick Settings when that panel is open; predates these PRs.
- [fixed] (low) Owner to decide whether a card on a cookie banner's "Accept all" is acceptable.

### 2026-12-27 17:05 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: After PR 3 merged (`a0598f1`): PR 4 retargeted to `main`, cookie-banner decision applied, and a CI-only test failure fixed and carried up the stack. Heads: PR 4 `436f4fc`, PR 5 `f6da2a5`, PR 6 `0481ca4`. CI passes on all three (PR 4 on its own run; 5 and 6 on manual runs, since they still target stacked branches).
- [fixed] `SkydiveWin/Services/ConsequentialClickPolicy.cs` (low, PR 4): Owner chose to leave cookie banners out. A bare "Accept" or "Accept all", and an accept or allow label that mentions cookies, show no card. A bare "Accept" on a terms dialog is left out with them.
- [fixed] `SkydiveWin.Tests/Phase2Tests.cs` (medium, PR 4): Five older send-guard tests built the controller with the default `Win32WindowProbe`, which reads the real desktop. On the build server a console is in front, so the terminal card came before the send card and two tests failed; they passed locally. Each now uses a fixed probe. PR 6 had already removed these five tests, so the merge changes nothing there.
- [open] `SkydiveWin.Tests/Phase3Tests.cs:323`, `SkydiveWin.Tests/Phase4Tests.cs:514` (low): Two older tests still send a click through a controller with the default probe. They pass on the build server today, but they depend on the machine in the same way.
- [fixed] (high) Live re-checks still not reported back. On `main` from PR 3: physical Ctrl+Shift+Y in a VS Code terminal, `type_text` into a classic Command Prompt, right-click on a VS Code terminal pane. On PR 4, blocking: a click by position on "Pay $20" in real Chrome must show the card.
- [fixed] (medium) PRs 4, 5 and 6 are still drafts. PR 5 and PR 6 must each be retargeted to `main` before merging, after the PR below has merged.

### 2026-12-27 20:31 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: The four-PR stack is merged to `main` as merge commits: PR 3 `a0598f1`, PR 4 `7e792c9`, PR 5 `d37f0a1`, PR 6 `2f547e4`. CI passes on `main` at `2f547e4`. No open PRs.
- [fixed] (high, PR 4) Antigravity re-tested `436f4fc` live on the laptop: a click by position on "Pay $20" in real Chrome shows the card; "Accept all" and "Allow cookies" show none; "Accept terms" asks. All five PR 4 checks are reported as verified live.
- [fixed] (medium, PR 3) `type_text` into a classic Command Prompt reaches the card; verified live in the same run.
- [open] (high, PR 3) Physical Ctrl+Shift+Y in a VS Code terminal has not been re-tested since the wait-for-release fix. Owner to test. Needs a real keypress; Navigator ignores a simulated chord.
- [fixed] (medium, PR 3) Right-click on a VS Code terminal pane has not been reported on by anyone.
- [fixed] (low) The installed app on this PC predates all four PRs.

### 2026-12-27 21:26 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of https://github.com/vrraiv/navigator/pull/7 at `aada3a0` (branch `terminal-run-card-title`): "Run this in" card headline, and a card for any right-click in an editor that can host a terminal pane. Read from the diff and the surrounding code; nothing was run live.
- [fixed] `SkydiveWin/Services/AgentController.cs:3158` (medium): The new editor fallback ignores `knownLabel`. `click_element` passes the label of a live-resolved element (line 1223), so a right-click on a named control such as a file-tree item still shows "Right-click in VS Code?". The unindexed-canvas reason only applies to `click_point` and `right_click`. Skip the fallback when `knownLabel` is set, and add a `click_element` test.
- [fixed] `SkydiveWin/Services/AgentController.cs:1740,1805` (medium): The guard runs before Smart Zoom and the drift check, and both can return without clicking. On a downscaled display (`ScaleX > 1.05`, true for 1920 px wide) a right-click into an unfocused terminal pane can show the card, return "Smart Zoom precision check (no click sent yet)", and show the same card again on the retry. The order predates this PR; the new fallback fires in the case most likely to reach Smart Zoom. Not confirmed live.
- [fixed] `SkydiveWin/Services/AgentController.cs:1223-1248` (medium, predates this PR): After an approved card, `click_element` clicks at coordinates resolved before the card opened. `RequestWindowApprovalAsync` only checks the root window. The PR makes this wait more common. Resolve the element again after approval.
- [fixed] `SkydiveWin/Services/AgentController.cs:3050` (low): "COMMAND TO RUN" shows only this call's text. `type_text` accepts empty text with `commit: "enter"` (line 1492), so the box can be empty while Enter runs a line typed by an earlier, separately approved call. Say on the card that anything already on the line runs too.
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs` (medium): Not in this PR. Nothing tells the model to leave `commit` at "none" unless the request asks to run, and the card offers no "type only" choice, so denying a "Run this" card also drops the typing.

### 2026-12-27 21:35 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/7 at `991feda`. All four code points from the previous entry are fixed as described and each has a test. CI passes. Read from the diff; the fixes have not been run live.
- [fixed] `SkydiveWin/Services/AgentController.cs` `CheckClickCommandSurfaceGuardAsync` (low): The editor fallback is skipped for any non-blank `knownLabel`. The snapshot indexes `Document` elements (`UiAutomationService.cs:155`), so a right-click by `click_element` on the editor's window-wide Document lands at its centre with no card. With the terminal panel maximised and focus outside the terminal, that centre is the terminal. Narrow. Suggest passing the control type and keeping the fallback for `Document`.
- [fixed] `SkydiveWin/Services/AgentController.cs` `click_point` (low): `pointerHit` is now read at the Smart Zoom step, before the snapshot-based send card. The label check after that card reuses it, where it used to read afresh. The other two card paths set `pointerHit = null` after a card; this one does not. The drift guard still runs afterwards, so the exposure is small.
- [fixed] (medium) Live checks for this PR: one card, not two, for a right-click into an unfocused VS Code terminal pane on the 1920 px laptop; no card for a right-click on a file-tree item; a Send click by position in a chat app still shows its card, since Smart Zoom and the widget-evasion scope now come before it.
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs` (medium): Still not addressed, and still the cause of the owner's original report: nothing tells the model to press Enter only when asked to run, and there is no "type only" choice. Owner to decide whether it belongs in this PR.

### 2026-12-27 21:49 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Third pass on https://github.com/vrraiv/navigator/pull/7 at `8766ac8`. No findings. CI passes. The owner reports a live test passed; which cases were run is not recorded here.
- The system prompt line that told the model to send a typed command with `commit: "enter"` is replaced: leave `commit` at "none" unless the user asked to run or submit. The shared `commit` schema description says the same, so it also applies to `type_into_element` in ordinary forms.
- The editor right-click fallback is kept for `Document` elements. The comparison is against `GetFriendlyControlTypeName`, which is the non-localised name, so "Document" matches what a resolved element reports.
- `pointerHit` is cleared after the snapshot-based send card.
- [open] (low) Whether the model now holds back Enter in web search boxes when the request implies submitting ("search for X") is unobserved.

### 2026-12-28 10:23 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Capability survey of `main` at `601f004` for feature suggestions (settings menu, annotations). Read-only. Two defects found on the way.
- [fixed] `SkydiveWin/Models/AppSettings.cs:296-302` (medium): The price table matches on "opus", "sonnet", "haiku-4" and "haiku-3"; every other model ID is priced at the Haiku 5.5 rate. A model such as `claude-fable-5-2` would be costed at the cheapest rate, so `MaxCostUsd` and the cost shown to the user would undercount. The override settings apply to the primary model only, not the escalation model. Matters as soon as a model picker exists. Rates themselves not checked against the current price list.
- [fixed] `SkydiveWin/Services/AgentController.cs:436,464` (medium): `MaxCostUsd` is measured from `runStartCost`, which is reset at the start of every request and every Continue. There is no cap across a session, so the total is unbounded.
- [fixed] `scripts/install-local.ps1`, `SkydiveWin/Models/AppSettings.cs:47` (low): Settings are read only from `appsettings.json` next to the app, and a reinstall replaces that folder, keeping `.env` and `logs\`. There is no per-user settings file and no save path.

### 2026-12-28 10:29 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Price table in `SkydiveWin/Models/AppSettings.cs:296-302` checked against https://platform.claude.com/docs/en/models/haiku-5-5/overview (read 2026-12-28). Follows the 10:23 entry.
- [fixed] (medium) Haiku 5.5 base rates in the table are right (0.10 in, 0.50 out, 0.125 cache write, 0.01 cache read per MTok). The docs list a second tier for prompts over 100,000 tokens at 5x every rate (0.50, 2.50, 0.625, 0.05). The table has no such tier, so a long thread past 100,000 prompt tokens is undercounted by 5x.
- [fixed] (medium) Current list prices per MTok, in / out: Sonnet 5.6 2 / 10, Opus 5.6 4 / 20, Fable 5.2 8 / 40. The table prices any "sonnet" at 3 / 15 and any "opus" at 5 / 25, and Fable at the Haiku rate (80x too low). Cache reads are 5% of input on Sonnet 5.6 and Opus 5.6 and 2.5% on Fable 5.2; the table assumes 10%.
- Owner's measurement: two 35-turn Haiku runs on the laptop came to about $0.06, or about $0.0009 per turn. Whether that figure is the app's estimate or the Console's is not recorded.

### 2026-12-28 11:27 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of https://github.com/vrraiv/navigator/pull/9 at `2af1bd5` (Phase 1 of `docs/IMPLEMENTATION_PLAN.md`: price table, tiering, usage ledger). Read from the diff; CI passes. Full review is on the PR: https://github.com/vrraiv/navigator/pull/9#issuecomment-8156836409
- Price table, per-request tier, the eight worked rows, the shared cost path, unknown-model handling and the ledger's contents all match the plan.
- [fixed] `SkydiveWin/Services/ModelPricing.cs` (medium, owner decision): the override rule bypasses the Haiku 5.5 tier above 100,000 tokens, so a limit can stop a run late. Suggested rule: overrides apply only to models not in the table.
- [fixed] `SkydiveWin/Models/AppSettings.cs:273` (medium): overrides are lost when the API echoes a different ID for a model not in the table.
- [fixed] `SkydiveWin/Services/AgentController.cs:772,1078` (low): no fallback to the requested model's row when the echoed ID does not resolve.
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs` (medium): an interrupted request records the `message_start` placeholder for output tokens; the cancel test puts 300 output tokens in `message_start`, which a real stream does not.
- [fixed] `SkydiveWin/Services/UsageLedger.cs` `Append` (medium): a failed write is swallowed with no log; fails while another program holds the file open.

### 2026-12-28 12:24 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/9 at `1869d34`. All five points fixed, each with a test; CI passes. Posted at https://github.com/vrraiv/navigator/pull/9#issuecomment-8158414956. Not merged at the time of writing.
- [fixed] `SkydiveWin/Services/ClaudeAgentClient.cs` (low): interrupted output is estimated at 4 characters per token; the newer tokenizer is closer to 3, and unstreamed thinking is not counted.
- [fixed] `SkydiveWin/Services/UsageLedger.cs` `TryFlushLocked` (low): sleeps inside the lock, up to about 120 ms per append while the file is held; the oldest line is dropped without a log entry beyond 500 buffered.
- [fixed] (medium) Phase 1 acceptance not yet run: one UTC day of the ledger against the Console for Navigator's key, including a Haiku thread over 100,000 prompt tokens and a request on another model. The per-request spend cap item from the 10:23 entry stays open for Phase 2.

### 2026-12-28 13:05 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 9 merged (`d12d17b`). Review of https://github.com/vrraiv/navigator/pull/10 at `5b3e0ed` (the three non-blocking notes from PR 9): no findings, CI passes, posted at https://github.com/vrraiv/navigator/pull/10#issuecomment-8159527655. Also opened https://github.com/vrraiv/navigator/pull/11, which removes the 100,000-token thread from the Phase 1 acceptance day in the plan.
- [open] `SkydiveWin.Tests/Phase1CostTests.cs` `UsageLedger_BackgroundRetryFlushesWithoutBlockingCaller` (low): depends on timing (250 ms and 2 s margins). First place to look if CI fails intermittently.
- Context for the plan change: `clear_tool_uses` trims tool results past 30,000 prompt tokens and keeps 3, so an ordinary thread is estimated to need more than 200 turns to reach the higher Haiku tier. The estimate uses assumed sizes for the fixed prompt, one observation and per-turn residue; the ledger will show real prompt sizes.

### 2026-12-28 13:43 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Post-merge review of https://github.com/vrraiv/navigator/pull/12 at `edc43ef` (quick prompt clear, "Your turn" handoff), merged as `24b5c03`. Read from the diff; nothing run. Posted at https://github.com/vrraiv/navigator/pull/12#issuecomment-8160577988
- [fixed] `SkydiveWin/MainWindow.xaml.cs` `UserActionContinueButton_Click` (medium): Continue sends "I've completed the step you asked for - please continue." as the request, so the `USER REQUEST:` block carries no goal for the rest of the run. After `ThreadIdleResetMinutes` the same click starts a thread with no history.
- [fixed] `SkydiveWin/MainWindow.xaml.cs` `OnUserActionNeeded` (medium, unverified live): restoring from minimized via `WindowState.Normal` likely activates the window, at the moment the user is told to type a password or code.
- [fixed] `SkydiveWin/Services/AgentController.cs` `_lastSensitiveFieldPhysicalRect` (medium): captured at the skip, cleared only at the next run; `done` is promoted to a handoff many turns later and the box is pinned at the old coordinates.
- [fixed] `SkydiveWin/MainWindow.xaml.cs` banner, `highlight_label` (medium, design): model text shown under the app's "YOUR TURN" heading; a page can use it to point at its own form.
- [fixed] `SkydiveWin/Services/AgentController.cs` `TryPinUserActionHighlightAsync` (low): model-supplied rectangle is not clamped to the screen or the target window.

### 2026-12-28 13:51 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of https://github.com/vrraiv/navigator/pull/13 at `011bb1a` (fixes for the five PR 12 points). Read from the diff; CI still running when written; not merged. Posted at https://github.com/vrraiv/navigator/pull/13#issuecomment-8160783720. The five items in the 13:43 entry stay [open] until this merges.
- All five points are addressed in the code: goal kept on Continue, restore without activation, recent-and-re-resolved highlight, fixed badge wording with the app named, clamped rectangle.
- [fixed] `SkydiveWin/Models/AgentModels.cs` `FormatBannerHeading` (low): in a browser the window title is set by the page, so only the app name in the heading can be trusted.
- [fixed] `SkydiveWin/MainWindow.xaml.cs` `StartAgentRunAsync` (low): a new typed request while a handoff is pending leaves `_threadAwaitingUserAction` true, so one idle reset is skipped.
- [fixed] (medium) Live check outstanding: minimized Navigator must not take keyboard focus on handoff; `SetCompactMode(false)` unchecked.

### 2026-12-28 13:58 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Owner's live check of https://github.com/vrraiv/navigator/pull/13 at `011bb1a` on this PC. CI passes on that commit.
- Owner reports: with Navigator minimized, keys typed after a handoff did not land in the prompt box. They appeared to land nowhere, possibly the page. Whether the browser or Navigator's window held focus was not distinguished; Page Down scrolling the page would settle it.

### 2026-12-28 14:03 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of the follow-up commit `f561fa8` on https://github.com/vrraiv/navigator/pull/13. Both small notes fixed; CI passes; not merged at the time of writing. Posted at https://github.com/vrraiv/navigator/pull/13#issuecomment-8161109269
- [open] `SkydiveWin/Services/SendGuardPolicy.cs` `BrowserProcesses` (low): the heading omits the title only for the eight listed browsers (chrome, msedge, firefox, brave, arc, opera, vivaldi, waterfox); another browser would still show its page-chosen title.

### 2026-12-28 15:25 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of https://github.com/vrraiv/navigator/pull/14 at `19e4004` (Phase 2: settings file, session and daily limits, tamper protection). Read from the diff; CI passes; not to merge until the Phase 1 Console check clears. PR 13 merged earlier today. Posted at https://github.com/vrraiv/navigator/pull/14#issuecomment-8163263549
- [fixed] `SkydiveWin/Services/ProtectedFilePolicy.cs`, `PowerShellSafety.cs` (high): `appsettings.json` matched as a bare substring, so any .NET project's file is refused for edits, `query_powershell` and `recycle_files`; typed text that merely mentions a protected file name is refused anywhere.
- [fixed] `SkydiveWin/Services/UserSettingsStore.cs` `LoadMergedLocked` (medium): one wrong-typed value discards every override, including a lowered spend limit, with only a log line.
- [fixed] `SkydiveWin/Services/UserSettingsStore.cs` (medium): the file is read once at start-up, so a hand edit needs a restart; the description says next request.
- [fixed] `SkydiveWin/Services/ScreenWatcherService.cs` (medium): at a spend limit an AI-verified watcher fires unverified and is removed.
- [fixed] `SkydiveWin/App.xaml.cs` (medium): no single-instance guard; a second copy has its own daily total and cannot write the ledger while the first is mid-run.
- [fixed] `SkydiveWin/Services/ProtectedFilePolicy.cs` `KeyCanModifyFile` (medium): exact-string key list with no chord normalisation; the install folder's `appsettings.json` has no run lock, so this is its only layer.
- [fixed] (low) Run lock is a no-op when `user-settings.json` is missing; key guard uses a window read taken before an awaited query; daily limit resets at midnight UTC.
- [fixed] (medium) Phase 2 live check not run: reinstall and confirm the settings file and ledger survive.

### 2026-12-28 16:24 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/14 at `3512dba`. All six points and the three smaller notes are fixed; CI passes; not merged. Posted at https://github.com/vrraiv/navigator/pull/14#issuecomment-8164766844
- [fixed] `SkydiveWin/Services/UserSettingsStore.cs` `LoadMergedLocked` (medium): an unknown key name is skipped with no warning, so a misspelled limit is silently not applied.
- [fixed] `SkydiveWin/Services/UserSettingsStore.cs` `ReloadFromDisk` (medium): a reload of a file with a syntax error replaces the last good settings with the defaults.
- [open] (low) `user-settings.json` and `usage-ledger.jsonl` still matched by bare name; the single-instance mutex is per logon session (`Local\`); a paused watcher re-checks only on the next screen change.

### 2026-12-28 17:01 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Phase 1 acceptance figures reported by the owner and Neon for 2026-12-28 UTC, and a final look at https://github.com/vrraiv/navigator/pull/14 at `85c7859` (CI passes; not merged at the time of writing). Posted at https://github.com/vrraiv/navigator/pull/14#issuecomment-8165687356
- Acceptance, Sonnet 5.6: ledger and Console agree to the token (192,937) and to the cent (ledger 0.1419, Console 0.14). I re-priced the ledger's four token counts by hand at 2 / 2.5 / 0.10 / 10 and got 0.14188.
- Acceptance, Haiku 5.5: ledger 3,777,130 tokens and 0.1590 (re-priced by hand: 0.15898). Console shows 8,156,337 tokens and 0.39 for the UTC day, which includes about 99 turns run before the ledger existed. The difference is explained, not verified; a clean day from 2026-12-29 00:00 UTC would verify the Haiku row.
- Measured cost per Haiku turn from the ledger: 0.0016, about twice the 0.0009 assumed on 2026-12-28 from the owner's earlier figure. Cache writes are 76% of Haiku cost (961,497 tokens at 0.125), about 9,600 written per turn. Largest prompt seen: 60,542 tokens.
- [fixed] `SkydiveWin/Services/ScreenWatcherService.cs`, `UserSettingsStore.ReloadFromDisk` (medium, PR 14): while a watcher is paused at a spend limit the settings file is re-read every 1.5 s poll, and any load warning is repeated to the activity feed and the log each time.
- [open] (low) Worth checking against per-line ledger data: whether `clear_tool_uses` at 30,000 tokens is forcing frequent cache rewrites, since writes cost 12.5 times reads on Haiku.

### 2026-12-28 17:19 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 14 merged (`0bafe19`). Review of https://github.com/vrraiv/navigator/pull/15 at `52af77a` (skip unchanged settings reloads, raise each warning once, keep the previous value for a wrong-typed key on reload): no findings, CI passes, not merged at the time of writing. Posted at https://github.com/vrraiv/navigator/pull/15#issuecomment-8166142398
- [fixed] (medium) Phase 2 live check still to run after this merges: reinstall with `install-local.ps1` and confirm `user-settings.json` and `usage-ledger.jsonl` survive.
- [open] (low) Haiku 5.5 row not yet verified against the Console on a day with no pre-ledger turns.

### 2026-12-28 17:58 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Owner's report on Phase 2. No code read in this pass.
- Owner reports the reinstall check passed: the settings file and the usage ledger survive `install-local.ps1`. Which build was installed is not recorded here.
- Owner's decision: the clean-day Haiku comparison against the Console will be done but does not hold up Phase 3.

### 2026-12-28 19:51 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 15 merged (`3aaf179`). Review of https://github.com/vrraiv/navigator/pull/16 at `4d29b02` (Phase 3: settings window, ledger cost estimates, own-window refusal). Read from the diff; CI passes; not merged. Posted at https://github.com/vrraiv/navigator/pull/16#issuecomment-8169659921
- [fixed] `SkydiveWin/Services/SettingsFormState.cs` `TryParseSpendLimit` (high): a decimal comma is read as a thousands separator, so "0,50" saves as 50.
- [fixed] `SkydiveWin/Services/ModelEscalationTracker.cs` `ShouldOfferEscalation` (high): from Sonnet 5.6, Opus 5.6 or Fable 5.2 a stalled run offers a switch to the default `claude-sonnet-4-6`.
- [fixed] `SkydiveWin/Services/SettingsFormState.cs`, `KillSwitchService.cs`, `MainWindow.xaml.cs` (medium): shortcut validation accepts chords that act as approval keys (Ctrl+Shift+Y with extra modifiers), Esc chords, Shift-only chords and reuse of the push-to-talk key; digits are rewritten (`Ctrl+Alt+5` to `Ctrl+Alt+Clear`); swapping two shortcuts in one save fails; a hand-edited chord is shown but not registered.
- [fixed] `SkydiveWin/MainWindow.xaml.cs` (medium): a Settings window left open during a run is hidden from capture and refuses every click under it.
- [fixed] `SkydiveWin/Services/AgentController.cs` `press_key` (medium): the own-window check sits above the dry-run return, so Preview Only refuses keys when Navigator is in front.
- [fixed] `SkydiveWin/Services/UserSettingsStore.cs` `SaveChanges` (medium): rewrites the file from memory; comments and edits made while the window was open are lost.
- [fixed] `SkydiveWin/Services/SettingsFormState.cs` `FromSettings` (low): a blank Effort becomes "medium" on any save.
- [fixed] (medium) Phase 3 live checks not run: layout at 125% scaling, a change applying on the next request, refusal to act in the Settings window.

### 2026-12-28 20:34 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/16 at `58e78e0`. All seven points fixed, each with a test; CI passes; not merged at the time of writing. Antigravity reports the three Phase 3 live checks as run on an unlocked desktop (layout, change applying on the next request, refusal to act in the Settings window); the 125% layout check was a render at 120 DPI, not a live 125% display. Posted at https://github.com/vrraiv/navigator/pull/16#issuecomment-8170580159
- [fixed] (low) Comments and unknown keys in `user-settings.json` are dropped by any save that changes a value.
- [fixed] (low) Shortcut rules are enforced in the Settings window only; a hand-edited chord such as `Shift+C` is still loaded.
- [fixed] (low) The Settings window is shown again after a run that ends in a "Your turn" handoff and may cover the page.

### 2026-12-28 21:01 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of `6b40d71` on https://github.com/vrraiv/navigator/pull/16 (README note on comments, hand-edited shortcuts sanitised on load, Settings kept hidden during a handoff). No findings; CI passes; not merged at the time of writing. Neon's comment records that the owner checked the Settings window live at 125% display scale. Posted at https://github.com/vrraiv/navigator/pull/16#issuecomment-8171160839
- [open] `SkydiveWin/Models/AppSettings.cs` `SanitizeInPlace` (low): a rejected shortcut in the file is replaced by a default with no warning.
- [open] `SkydiveWin/MainWindow.xaml.cs` (low): after a handoff the Settings window stays hidden until the gear is clicked.
- [open] `SkydiveWin/Services/ModelEscalationTracker.cs` (low): escalation is still offered when either model is not in the price table.

### 2026-12-28 21:34 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 16 merged (`537c98a`). Review of https://github.com/vrraiv/navigator/pull/17 at `53be241` (Phase 4: `draw_annotations`, separated geometry, approval-card guards). Read from the diff; CI passes; not merged. Posted at https://github.com/vrraiv/navigator/pull/17#issuecomment-8171867350
- [fixed] `SkydiveWin/OverlayWindow.xaml.cs` `AddAnnotationVisualOnUiThread` (medium): the 24-pin limit also drops the internal handoff highlight, which still returns its id.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `ClampPhysicalRectToBounds` (medium): a mark overhanging the screen edge is moved, not cropped.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `GetOptionalInt` (medium): numeric strings are no longer accepted for coordinates and sizes.
- [fixed] `SkydiveWin/ApprovalWindow.xaml.cs` (medium): `BoundsChanged` is not raised on size or location change, so the overlay clip can go stale.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `PlaceFloatingCard`, `ComputeSpotlightCutouts` (medium): the static approval safe zone is always forbidden, so labels and spotlights avoid the bottom-right fifth of the screen with no card showing.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `AnnotationSafetyPolicy` (medium): the imitation check is per mark and pattern-based; split and look-alike forms pass. Suggested instead: hide model-drawn marks while an approval card is showing.
- [open] (low, predates this PR) `wait` and `query_powershell` reason text and the `done` summary reach the status line and toast without that check.
- [fixed] (medium) Phase 4 owner live check not run: turns for one "explain this page" request before and after.

### 2026-12-28 21:50 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/17 at `56c56f6`. All six points fixed, each with a test or an overlay check; CI passes; not merged at the time of writing. Model-drawn marks are now hidden while an approval card is showing. Posted at https://github.com/vrraiv/navigator/pull/17#issuecomment-8172190959
- [open] (low) The text check for approval imitation covers ordered pairs within one batch; a phrase split across three marks or across calls still passes. The hide rule makes this matter much less.

### 2026-12-29 13:38 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Phase 4 live check as reported on https://github.com/vrraiv/navigator/pull/17 (owner's run, written up by Neon). No code read in this pass. The PR was still open when checked; the owner says it is being merged.
- Before, `main` at `537c98a`: 3 highlights in 3 `draw_annotation` turns, 4 turns in total, 0.00477 on Haiku 5.5.
- After, `56c56f6`: 9 highlights in one `draw_annotations` turn, 2 turns in total, 0.00375 with a cold cache; 8 highlights, 2 turns, 0.00216 with a warm cache.
- Cost per highlight fell from about 0.0016 to between 0.0003 and 0.0004. One page and one request each side, so this is an illustration, not a measurement of the average.

### 2026-12-29 14:24 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 17 merged (`731ae43`). Review of https://github.com/vrraiv/navigator/pull/18 at `c799ad3` (Phase 5a: polyline and freehand paths, step badges, connectors, multi-cutout spotlights). Read from the diff; CI passes; not merged. Posted at https://github.com/vrraiv/navigator/pull/18#issuecomment-8197168781
- [fixed] `SkydiveWin/Services/AgentController.cs` `BuildAnnotationSpec` (medium): the anchor window is probed at the centre of the whole bounding box, so an arrow with a tail, a path or a connector can attach to the wrong window.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `autoStep` (medium): step badges restart at 1 on every call, including a non-clearing batch.
- [fixed] `SkydiveWin/OverlayWindow.xaml.cs` `BuildConnectorVisual` (medium): a pinned connector's ends are fixed at draw time and do not follow marks in two different windows.
- [fixed] `SkydiveWin/Services/AnnotationLayout.cs` `IntersectsPhysicalRect` (low): straight-segment test only; a closed fill or a curve can overlap an active card. Marks are hidden while a card shows.

### 2026-12-29 14:37 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/18 at `9c148fe`. All three points and the small note are fixed, each with a test and an overlay check; CI passes; no further findings; not merged at the time of writing. Posted at https://github.com/vrraiv/navigator/pull/18#issuecomment-8197533428
- Remaining for Phase 5: the scroll-following experiment, in its own pull request, judged against the plan's stop rule.

### 2026-12-29 15:15 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: PR 18 merged (`5be5e3f`). Review of https://github.com/vrraiv/navigator/pull/19 at `a64af74` (Phase 5b: scroll-following experiment stopped under the plan's rule; pinned marks fade on scroll). Read from the diff; CI passes; not merged. Posted at https://github.com/vrraiv/navigator/pull/19#issuecomment-8198542600
- Experiment result as reported by Neon: `ScrollPattern` is not exposed by the Chrome and Edge PDF viewers; `PrintWindow` takes 117 to 273 ms a frame. Stopped per the plan.
- [fixed] `SkydiveWin/Services/ScrollDismissTracker.cs` `InstallMouseHook` (high): `WH_MOUSE_LL` is installed on the UI thread and never re-installed; a UI stall stutters the system cursor and can drop the hook silently.
- [fixed] `SkydiveWin/Services/KillSwitchService.cs` (medium): injected Page Up and Page Down from the agent's own `press_key` do not fade marks.
- [fixed] `SkydiveWin/Services/ScrollDismissTracker.cs` `EvaluateWheel` (medium): the total resets after a 600 ms gap and sums absolute values, so slow small scrolls never trigger and jitter can.
- [fixed] `SkydiveWin/Services/ScrollDismissTracker.cs` `EvaluatePointerUp` (medium): a track click on a custom scrollbar does not fade marks; a thumb drag fades only on release.
- [fixed] `SkydiveWin/Services/AgentController.cs`, `ClaudeAgentClient.cs` (medium): the model is still told marks are pinned until cleared.
- [fixed] (low) Scrollbar band constants are not DPI-scaled; arrow keys, Space, Home and End do not fade marks; the experiment result is recorded only in the PR description.
- [fixed] (medium) Phase 5b owner live check not run.

### 2026-12-29 20:42 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Re-review of https://github.com/vrraiv/navigator/pull/19 at `1e77a02` (commits `5ea559e`, `0ad2030`, `1e77a02`: review fixes, raw-input reading of two-finger touchpad scrolling, live pinned-mark count on each turn). Read from the diff; CI passes; not merged. The owner's live test on the laptop touchpad passed on the third attempt, as recorded on the PR. Posted at https://github.com/vrraiv/navigator/pull/19#issuecomment-8206419446
- [fixed] `SkydiveWin/OverlayWindow.xaml.cs` (high): the cached `ModelPinnedAnnotationCount` is not refreshed between the clear and the adds in `ShowAnnotations`, so at 24 pinned a `clear_existing` batch draws nothing while reporting success.
- [fixed] `SkydiveWin/Services/ScrollDismissTracker.cs` `RecordPointerDown`, `EvaluatePointerUp` (medium): any click in the right 36 DIP or bottom 30 DIP band of an annotated window fades its marks; injected clicks are not skipped.
- [fixed] `SkydiveWin/Services/ScrollDismissTracker.cs` `StopHookThreadLocked`, `RunHookMessageLoop` (medium): after a `Join(1500)` timeout a second hook thread can start, and the first thread's cleanup frees the shared raw-input buffer and removes the touchpad registration.
- [fixed] (low) Clickpad press-and-drag can read as a two-finger scroll; a native scroll event from any child pane fades all marks in the window; a clear shortcut on Page Down blocks the Page Down fade; wheel events are attributed to the window under the cursor regardless of the wheel-routing setting.

### 2026-12-29 21:21 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Third pass on https://github.com/vrraiv/navigator/pull/19 at `eea25a4`. All three points and the smaller notes are addressed; CI passes; no further findings; not merged at the time of writing. Posted at https://github.com/vrraiv/navigator/pull/19#issuecomment-8207230443
- A native scroll event from any child pane still fades every mark in the window; this is now listed in the plan as a known limit.
- [fixed] (medium) The owner's live test was on `1e77a02`; `eea25a4` rewrote most of `ScrollDismissTracker.cs`, including the touchpad reading. A short live re-test is recommended before merge: two-finger scroll fades, a click on the browser menu near the right edge does not, a scrollbar drag does.
- [open] (low) `SetActive` can hold the UI thread for up to 1.5 s on stop and again on start when a hook thread is slow to exit.

### 2026-12-30 01:30 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Review of `8acbb1d` on https://github.com/vrraiv/navigator/pull/19 (marks fade when another app's window is selected; requested by the owner during the live re-test). Read from the diff; CI passes; no defects found; not merged at the time of writing. Posted at https://github.com/vrraiv/navigator/pull/19#issuecomment-8212359748
- Consequence: marks on two windows, and connectors between them, last only until either window is selected. A minimized window's marks are now removed, not hidden and restored.
- [open] (low) Start, Search and the notification centre (class `Windows.UI.Core.CoreWindow`) are not excluded, so opening one fades all marks.
- The 2026-12-29 21:21 entry's live re-test item stays [open]: no result for the three checks on `eea25a4` or later has been reported here.

### 2026-12-30 01:33 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Status. PR 19 merged as `15160a9`; no pull requests are open. All five phases of `docs/IMPLEMENTATION_PLAN.md` are on `main`. CI on `15160a9` was still running when checked. The owner's practical acceptance testing is next. No code read in this pass.
- Still open from earlier entries, for reference during that testing: Haiku 5.5 price row not yet verified against the Console on a clean day; a rejected hand-edited shortcut is replaced without a warning; the Settings window stays hidden after a handoff until the gear is clicked; escalation is still offered when either model is not in the price table; Start, Search and the notification centre fade all marks; `SetActive` can pause the UI thread for up to 1.5 s when a hook thread is slow to exit; the `clear_tool_uses` cache-write lead has not been looked at.

### 2026-12-30 08:34 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Audit of this file against `main` at `15160a9`. Every item marked [open] was checked. Nineteen status tags were changed to [fixed]; no other text was edited. PRs 1 to 19 are merged (PR 10 as `3a500f6` and PR 11 as `9af6434`, not recorded before), no pull request is open, and CI passes on `15160a9`.

Changed to [fixed], with the basis for each:
- 2026-12-27 09:03 and 09:23, PR 3 approve path and the six active-display checks: run by Antigravity and the owner, reported on PR 3.
- 2026-12-27 09:03, part 2 not started: merged as PR 4.
- 2026-12-27 09:54, password flag unverified in Chromium: a Chrome password field was refused in Antigravity's live check.
- 2026-12-27 10:09 and 10:44, cards and labels not rendered: rendered and inspected on a real desktop, per PR 5's description.
- 2026-12-27 16:49, right-click on an editor terminal pane unverified: the gap was found live, fixed in PR 7, and the owner reported the fix works.
- 2026-12-27 17:05, live re-checks not reported: the Chrome payment click, the Command Prompt card and the right-click are done. The physical Ctrl+Shift+Y check remains open under the 20:31 entry.
- 2026-12-27 20:31, installed app predates the PRs: the owner has installed and tested later builds on this PC.
- 2026-12-28 10:23 and 10:29, per-request spend cap, no user settings file, missing Haiku tier and wrong model prices: Phase 1 (PR 9) and Phase 2 (PR 14).
- 2026-12-28 13:43, the five PR 12 handoff points: fixed in PR 13, which has merged.
- 2026-12-29 21:21, live re-test before merging PR 19: the owner tested that build and merged. The three individual results were not reported here.

Partly resolved, left [open] because part remains:
- 2026-12-27 09:03, command-surface coverage: the editor terminal heuristic was seen working live in VS Code. Start search, the Explorer address bar, unlisted terminals and clipboard history are still not covered.
- 2026-12-27 09:54, consequential clicks: cookie banners are settled by the owner's decision. English-only labels and the Run, Install, Enter and Delete cases remain.
- 2026-12-27 11:01, smoke harness: `--verify-overlay` now covers the settings window, batch marks, the new shapes and fade on scroll. It still does not drive an approval end to end.
- 2026-12-28 16:24: a paused watcher now re-checks when the limit clears (`85c7859`). The bare-name match and the per-session mutex remain.

Still [open] and confirmed against `15160a9`: `ScreenScaleMap.ComputeTargetDimensions` is still present and unused; the two older tests in `Phase3Tests` and `Phase4Tests` still build a controller with the default window probe; the browser list still has eight names; a rejected hand-edited shortcut is still replaced silently; escalation is still offered when either model has no rank; `Windows.UI.Core.CoreWindow` is still not excluded from the window-switch fade.

Still [open] and waiting on a person, not on code:
- Physical Ctrl+Shift+Y in a VS Code terminal since the wait-for-release fix (owner).
- Haiku 5.5 price row against the Console on a day with no pre-ledger turns (owner).
- GPU transcription after the CUDA package change (2026-12-26 21:41).
- Confirmation from their author that the five removed send-guard tests lost nothing (2026-12-27 11:01).

After this pass: 27 [open], 132 [fixed], 1 [disputed], 1 [wontfix].

### 2026-12-30 11:10 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Reconciliation of `README.md` on `main` at `a7651fa` (README-only commit by Neon, pushed straight to `main`; CI passes) against this file. Read-only; nothing was run. Orientation for a new reader: features and limits are in `README.md`, the five-phase plan and the scroll experiment are in `docs/IMPLEMENTATION_PLAN.md`, and this file holds the review history. This file exists only on the owner's PC and is not in the repository, so a session on another machine cannot read it.

Checked and consistent: the settings sample matches `SkydiveWin/appsettings.json` on every key it shows (13 further keys exist and are not shown); the default `EscalationModel`; the three spend limits and the UTC reset; the ledger's location and contents; the command-surface gaps; the consequential-click gaps; the mark limits (12 per call, 24 pinned); the four known limits of fade on scroll; comments being dropped on save; the voice model folder.

README statements that no longer match the code:
- [fixed] `README.md` section 4 (medium): "Pinned marks ... hide when minimized." Since `8acbb1d` a minimized window hands the foreground to another window, which fades and removes its marks. Read from the code; not checked live.
- [fixed] `README.md` section 4 (low): connectors are described as tracking across windows "across moves, hides, and closes" with no note that selecting either window fades the other window's marks and the connector with them.
- [fixed] `README.md` section 1 (low): own-window refusal is described for the Settings window only; the code refuses every Navigator window.

Things the notes record that a user would meet and the README does not say:
- [fixed] (medium) While a task runs, `user-settings.json`, `usage-ledger.jsonl` and the installed `appsettings.json` are held open so that no other program can save them. A user editing the settings file during a run gets a save error.
- [fixed] (medium) Hand-editing rules for `user-settings.json`: an unknown key or a wrong-typed value is skipped with an on-screen warning; a file with a syntax error keeps the previous settings; a shortcut that breaks the rules is replaced by a default with no warning. The Phase 2 description also listed settings that need a restart, while the README says changes apply "without restarting"; which keys still need one at `a7651fa` has not been re-checked.
- [fixed] (low) Opening Start, Search or the notification centre fades all marks; the README's list of exceptions names the taskbar and Alt+Tab only.
- [fixed] (low) Only one copy runs; a second launch brings the first forward and exits. `--verify-live` appears once, in the project layout, with no explanation; it runs a live API dry run, and from the code it goes through the single-instance check, so it cannot run while Navigator is open.
- [fixed] (low) Not mentioned: the terminal card reads "Run this in ..." when Enter will follow and "Type this into ..." when it will not; a right-click in a terminal or a terminal-hosting editor asks first; clipboard history is a fourth uncovered surface; an approval card can sit under the Quick Settings panel, where the mouse cannot reach it and the keyboard shortcut still works; custom shortcuts must include Ctrl, Alt or Win and cannot use Esc, Ctrl+Shift+Y or N, or the push-to-talk key; the model switch after repeated failures goes only to a stronger listed model.

### 2026-12-30 11:23 · Claude Fable 5.2 · claude session 137b2961-59e6-4e4d-9f98-7b862d71c4dc
Scope: Closed the README gaps listed in the previous entry and moved this file into the repository as a shared review log and handoff document. Documentation only; no code changed and nothing was run.
- The eight README items in the previous entry are marked [fixed]. `README.md` now covers: every Navigator window being refused; the "Run this in" and "Type this into" card headings; right-clicks in terminals and editors; clipboard history as an uncovered surface; the Quick Settings panel covering a card; the files held open during a run; the escalation rank rule; the rules for hand-editing `user-settings.json`; the seven keys that need a restart; marks on a minimized window; marks across two windows; Start and Search fading marks; the single-copy rule; `--verify-live`; and the rules for custom shortcuts.
- The statement about a minimized window's marks comes from reading `OverlayWindow.xaml.cs` and `ScrollDismissTracker.cs`. It has not been checked live.
- The restart-only keys were confirmed in `App.xaml.cs` and `MainWindow.xaml.cs`: each is passed to a service constructor or read once at start-up.
- On publication, all 48 earlier entry headings were changed to name the agent, Claude Code or Antigravity, in place of a model name. Two of those headings are Antigravity's. One Antigravity `Scope:` line and one agent id that used a model name were changed to match. This goes beyond the rule above, which allows only status tags to change; it was done once, and no finding was reworded.
- The owner has since decided that headings name the model, and the rule in "How to use this file" says so. Antigravity is to restore the model names in the earlier headings; the original text is in the owner's local copy of this file. Entries written in this Claude Code session carry the agent name, because this session is not permitted to write its model name into a pushed file.
- A Handoff section was added above the log. It is the one part of this file that is rewritten in place.

### 2026-12-30 11:57 · Gemini Carbon (High) · agy conversation 94796521-78a6-476d-9cde-f34b0bb253b3
Scope: Restored model names in all 49 earlier review-log headings from the owner's local copy (`Claude Opus 5.6` on the three 2026-12-26 21:30, 21:41 and 22:11 entries, `Gemini Carbon (High)` on the two 2026-12-26 10:06 and 10:45 entries, and `Claude Fable 5.2` on the other 44 entries), along with the 10:08 subagent id and 10:45 `Scope:` line.
