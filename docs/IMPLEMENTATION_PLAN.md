# Implementation plan: accurate cost, a settings menu and richer annotations

This plan was written on December 28, 2026, against `main` at `601f004`. It covers three pieces of work in the order the owner chose: fix the price table, add a settings menu, and then enrich the onscreen annotations. Nothing in it has been built yet.

## Why this order

Navigator stops a request in two ways. The first is a turn limit (`MaxTurns`, 35 by default), after which the user clicks Continue. The second is an estimated spend limit (`MaxCostUsd`, 1.00 by default). The owner measured two 35-turn runs on Claude Haiku 5.5 at about 6 cents in total; that is, roughly 0.09 cents a turn. At that rate the spend limit allows more than 1,000 turns, so the turn limit is the only one that binds today.

The owner would like to allow longer runs when they are worth paying for, and to choose the starting model. Both depend on a cost figure that can be trusted, and the current one cannot be trusted for every model. The annotations come last because they do not depend on either.

There are three known problems with cost today:

1. **Unknown models are priced at the cheapest rate.** `AppSettings.GetRatesPerMillion` matches on "opus", "sonnet", "haiku-4" and "haiku-3", and prices everything else as Haiku 5.5. Claude Fable 5.2 would be costed about 80 times too low.
2. **The table has no second tier for Haiku 5.5.** A request whose prompt is over 100,000 tokens is billed at five times every rate.
3. **The spend limit is per request.** It is measured from `runStartCost` in `AgentController`, which resets at every request and every Continue, so a session has no total limit.

## Roles and working rules

Neon (Antigravity) implements Phase 1, and the owner assigns each later phase when it starts. Claude Code reviews each pull request. The owner decides open questions, runs the live checks that need a person and merges.

- **One pull request per phase, against `main`.** Each phase merges before the next one branches. CI runs only on pull requests that target `main`.
- **Tests never read the real desktop.** Every controller built in a test takes a stand-in window probe. The older send-guard tests failed on the build server for this reason.
- **CI must pass on the pull request itself**, not only locally.
- **Each phase names its live checks** and who runs them, and they are reported on the pull request before it merges.
- **Review findings go on the pull request** as comments, one per pass, with a file and line for each.

## Phase 1: accurate cost

### The calculation

$$
\text{cost} = \frac{I \cdot r_{in} + W \cdot r_{write} + R \cdot r_{read} + O \cdot r_{out}}{1{,}000{,}000}
$$

Here $I$, $W$, $R$ and $O$ are one request's uncached input, cache-write, cache-read and output tokens, as the API reports them in `usage`. The four rates are prices per million tokens, taken from the model. For Haiku 5.5 they also depend on the prompt length of that one request:

$$
\text{higher tier} \iff I + W + R > 100{,}000
$$

Each request is priced on its own. A long thread pays the higher rates only on the requests that are over the threshold, and a cache hit does not exempt a request.

### The price table

These rates were read from the [pricing page](https://platform.claude.com/docs/en/about-claude/pricing) on December 28, 2026. They are in US dollars per million tokens. Navigator sets `cache_control` to `ephemeral` with no `ttl`, so the five-minute cache-write rate applies.

| Model ID | Input | Cache write (5 min) | Cache read | Output |
|---|---|---|---|---|
| `claude-haiku-5-5`, prompt up to 100,000 tokens | 0.10 | 0.125 | 0.01 | 0.50 |
| `claude-haiku-5-5`, prompt over 100,000 tokens | 0.50 | 0.625 | 0.05 | 2.50 |
| `claude-haiku-4-5` | 1 | 1.25 | 0.10 | 5 |
| `claude-sonnet-4-6` | 3 | 3.75 | 0.30 | 15 |
| `claude-sonnet-5-6` | 2 | 2.50 | 0.10 | 10 |
| `claude-opus-5-6` | 4 | 5 | 0.20 | 20 |
| `claude-fable-5-2` | 8 | 10 | 0.20 | 40 |

`claude-sonnet-4-6` is in the table because it is the current default for `EscalationModel`.

### What to build

- **A table keyed by model ID.** A dated or suffixed ID resolves to the row for its model. No row is chosen by a substring such as "sonnet".
- **No cheap fallback.** A model that is not in the table is reported as "price unknown". For the spend limits it is costed at the highest rates in the table, so that an unknown model can stop a run early but never late.
- **Tiering per request.** The tier is chosen from that request's own $I + W + R$, not from running totals.
- **One code path.** The turn cost in `AgentController` and the watcher check in `ScreenWatcherService` (which builds a throwaway `AppSettings` today) both call the same function, with the model that served the request.
- **A usage ledger.** One line per API request, in a file under `%LocalAppData%\Navigator\` and outside `app\` so that a reinstall keeps it. Each line holds the UTC time, the model, the four token counts, the tier, the cost and whether the request came from the agent or a watcher. It holds no prompt text and nothing read from the screen.
- **Usage from interrupted requests.** Neon should check whether a request that is cancelled or fails mid-stream still adds the usage the API reported, and say what was found in the pull request.

The four per-million override settings (`InputCostPerMillionTokens` and the others) need a stated rule for how they interact with the table and the tier. The pull request should propose one.

### Unit tests

The table below gives rows to test, worked by hand from the rates above. Costs are in US dollars.

| Model | $I$ | $W$ | $R$ | $O$ | Prompt | Expected cost |
|---|---|---|---|---|---|---|
| Haiku 5.5 | 4,000 | 4,000 | 80,000 | 300 | 88,000 | 0.00185 |
| Haiku 5.5 | 4,000 | 4,000 | 95,000 | 300 | 103,000 | 0.0100 |
| Haiku 5.5 | 10,000 | 0 | 90,000 | 0 | 100,000 | 0.0019 |
| Haiku 5.5 | 10,001 | 0 | 90,000 | 0 | 100,001 | 0.0095005 |
| Sonnet 4.6 | 4,000 | 4,000 | 80,000 | 300 | 88,000 | 0.0555 |
| Sonnet 5.6 | 4,000 | 4,000 | 80,000 | 300 | 88,000 | 0.029 |
| Opus 5.6 | 4,000 | 4,000 | 80,000 | 300 | 88,000 | 0.058 |
| Fable 5.2 | 4,000 | 4,000 | 80,000 | 300 | 88,000 | 0.10 |

The second row costs five times what the base tier would give for the same tokens (0.0020). The third and fourth rows sit on either side of the threshold: exactly 100,000 tokens is still the lower tier.

Further tests:

- An unknown model ID is reported as unknown and costed at the highest rates.
- A dated ID resolves to its model.
- A watcher check and an agent turn with the same tokens and model cost the same.
- A ledger line is written for each request and holds no text.

### Acceptance

The owner compares one UTC day of the ledger with the Console's figures for Navigator's own API key, about 24 hours later, because Console data can take that long to arrive.

- **The day covers ordinary use and a second model.** It includes ordinary Haiku threads and at least one request on another model.
- **The higher Haiku tier is not part of the acceptance day.** Navigator asks the API to drop old tool results once a prompt passes 30,000 tokens, keeping the last three (`clear_tool_uses` in `ClaudeAgentClient`). A thread of ordinary clicking and typing is therefore estimated to need more than 200 turns to reach 100,000 prompt tokens, which would be hard to produce on purpose. The tier rests on the unit tests and the pricing page.
- **The largest prompt of the day is noted.** It is the highest $I + W + R$ on any ledger line, and it shows how close real use comes to the threshold.
- **Estimated lines are set aside.** A ledger line marked `outputEstimated` or `interrupted` carries an estimate of its output tokens, so it is left out when output tokens are compared.
- **Tokens and dollars are compared separately.** The token totals by type test whether the ledger is complete. The dollar total tests the price table.
- **Check first what the Console can filter.** It has not been confirmed that the Console's Cost page filters by API key. If only the Usage page does, the acceptance is the token match together with a total priced by hand from the table above.

If the figures do not agree closely, the difference is investigated before Phase 2 uses dollars as a limit.

### Not in this phase

The settings file, the session and daily limits, the model picker and any new screen.

## Phase 2: settings file and limits

- **Build:** A per-user settings file under `%LocalAppData%\Navigator\`, layered over the defaults in `appsettings.json`. The value limits now in `AppSettings.Load` run on the merged result. Add a session limit and a daily limit that include watcher checks; the daily limit reads the ledger. Add a starting model, which applies to the next new thread because a running thread keeps its model. Every other change applies at the next request, never during a run, and the pull request lists any setting that needs a restart.
- **Unit tests:** Layering, value limits, a malformed file, and each limit stopping a run.
- **Safety tests:** The agent cannot raise its own limits. `query_powershell` and `recycle_files` are refused on the settings file and the ledger.
- **Open requirement:** The existing guards do not ask before typing into an ordinary editor, so the agent could open the settings file in Notepad and raise a limit, or edit the ledger and reset the daily limit. The pull request must say how both files are protected when they are edited outside the settings window, and include a test for it.
- **Live check (owner):** Reinstall with `install-local.ps1` and confirm the settings and ledger survive.

## Phase 3: settings window

- **Build:** A window that sets the starting model by its plain name, the run length as presets, the three spend limits, effort, approval timeouts and hotkeys. Next to each run length it shows an estimate such as `about $0.09 for 100 turns on this model`, from the ledger's measured cost per turn. The safeguard switches (`GateMessagingSend`, `GateConsequentialClicks`) are not in it.
- **Unit tests:** The estimate text, and what is saved for each control.
- **Live checks (owner or Antigravity):** Layout at 125% scaling, a change taking effect on the next request, and Navigator refusing to click or type in its own settings window.

## Phase 4: several marks in one call

Parallel tool use is off, so each `draw_annotation` call costs one turn. Six highlights cost six turns.

- **Build:** A tool that takes an array of marks, with a limit per call and a limit on the total number pinned. The parsing and geometry are separated from the WPF drawing so that they can be tested without a screen.
- **Unit tests:** Parsing, both limits, and a mark never covering or imitating an approval card.
- **Live checks:** `--verify-overlay` extended to draw a batch. The owner counts turns for one "explain this page" request before and after.

## Phase 5: new shapes, then scroll-following

- **Build:** Freehand paths and polylines, numbered step badges, connectors between two marks and more than one spotlight cutout. Each has a geometry test and an overlay check.
- **Scroll-following is a time-boxed experiment.** Marks track their window today, not its content, so they drift when a page scrolls. If marks cannot follow a scrolling PDF and a browser page reliably, the experiment stops and marks fade on scroll instead.
  - **Experiment result (December 29, 2026 — stopped, switched to fade-on-scroll):** Measured against live Chrome HTML, Chrome PDFium, and Edge Acrobat PDF windows:
    1. **UI Automation `ScrollPattern`:** Fast on top-level Chrome HTML (~1.15 ms/read across scrollable descendants), but absent or unreliable on Chrome PDFium and Edge Acrobat PDF viewers, and drifts on sticky headers, nested scroll containers, and dynamic page heights.
    2. **Visual / pixel tracking (`PrintWindow`):** Measured 117–273 ms/frame on Chrome and Edge (~4–8 FPS lag), and fragile around sticky browser chrome, occlusion, blank PDF margins, and fast scroll flings.
    3. **Decision:** Stopped scroll-following per the rule above and implemented per-window **fade-on-scroll and window switch** for anchored model-drawn marks (and linked connectors) on mouse wheel, two-finger Precision Touchpad (via on-demand HID Raw Input `0x0D/0x05` so DirectManipulation apps like Edge, Chrome, and PDFs are covered), `PageUp` / `PageDown`, native `OBJID_VSCROLL` / `OBJID_HSCROLL`, DPI-scaled scrollbar-band clicks/drags, and selecting another external window (`EVENT_SYSTEM_FOREGROUND`, while keeping marks alive when focusing Navigator itself, owned popups/menus, or the taskbar/Alt+Tab switcher), leaving handoff prompts and marks on other windows untouched.
  - **Known limitations:**
    - Arrow keys, Space, Home, and End are intentionally excluded so normal typing and cursor navigation do not dismiss pinned marks.
    - Following a link or in-page navigation changes page content without a scroll event, leaving marks on screen until cleared or scrolled; fading a mark when the pixels under it change is a candidate follow-up if needed later.
    - Marks are anchored per top-level window rather than per child pane, so a native scrollbar event from a child pane fades every model-drawn mark in that window.
    - Custom scrollbars that do not expose a Win32 or UI Automation scrollbar control (such as Chromium's canvas scrollbars) fall back to drag-only detection so ordinary clicks near the window edge (menus, extension buttons, status-bar controls) do not dismiss marks.

## Later, for the owner to decide after Phase 5

A click-through drawing layer that accepts restricted SVG, formatted text and maths in notes (KaTeX is already bundled for artifacts), saving an annotated screenshot, a tool that reads a window's text directly, a tool that opens an app or link, watchers that start a routine, more than one monitor, and spoken replies.
