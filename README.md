# Claude Mirror

A native Windows (WinUI 3) desktop app that shows your **Claude Code usage**: real
rate-limit status (5-hour and weekly windows, straight from Claude Code's own cache),
token usage per day / project / model / session, and estimated cost — with a colored
usage indicator drawn directly on the **taskbar button** (green → yellow → red).

A native **macOS** version (SwiftUI + Swift Charts) lives in `macos/`: the same pages and
analysis, with the live limits in the **menu bar** and on the **Dock icon** instead of the
taskbar. See [Quick start (macOS)](#quick-start-macos).

## Quick start (Windows)

Prerequisites: [.NET SDK 10](https://dotnet.microsoft.com/download) (or VS 2022 with
the Windows App SDK workload) on Windows 10 17763+ / Windows 11.

```powershell
# run the app
dotnet run --project windows/src/ClaudeMirror.App

# run the tests
dotnet test windows/tests/ClaudeMirror.Core.Tests

# quick CLI summary of your usage (same engine as the app)
dotnet run --project windows/tools/ClaudeMirror.Cli
#   add --insights for the local tips, --coach for the companion summary,
#   --insights-ai to also ask Claude
```

`dotnet run` launches the app unpackaged-with-identity (debug). Closing the window
hides it to the background — the taskbar usage strip stays live; right-click the strip
to exit. The window auto-refreshes every 60 seconds.

## Quick start (macOS)

Prerequisites: macOS 14 (Sonoma) or later with Xcode 16 or the Command Line Tools
(`xcode-select --install`).

```sh
# run the app straight from the package
cd macos && swift run ClaudeMirror

# run the tests (the core also builds and tests on Linux)
cd macos && swift test

# quick CLI summary of your usage (same engine as the app)
cd macos && swift run claude-mirror --insights --coach

# build "Claude Mirror.app" (universal, ad-hoc signed) + a ZIP into macos/dist/
macos/scripts/build-app.sh 0.1.0
```

Move `Claude Mirror.app` to `/Applications`. The app is ad-hoc signed, so the first launch on
another Mac needs right-click › **Open** (or System Settings › Privacy & Security › *Open Anyway*).

What's different from Windows, and why:

| Windows | macOS |
|---|---|
| Taskbar strip `5h 24% · 7d 68%` | **Menu bar item**: two mini bars + `5h 24% · 7d 68%`; click it for a panel with both meters, reset times, the data source, Refresh, Settings and Quit |
| Dynamic taskbar icon with two bars | **Dock icon** redrawn with live 5h/7d bars (green < 70%, amber < 90%, red beyond); the normal icon returns when there's no limit data |
| Window title with the percentages | Window subtitle (`Claude Mirror — 5h 13% · 7d 32%`) |
| Navigation pane + Settings page | Sidebar (Dashboard, Breakdown, Insights, Personalized tips) + a standard **Settings window** (⌘,) |
| Breakdown tabs | Segmented control in the toolbar; Sessions is a sortable native table with search |
| `shell:startup` shortcut | **Open at login** toggle in Settings (system Login Items) |
| Credentials in `~/.claude/.credentials.json` | Same file, else the `Claude Code-credentials` **Keychain** item Claude Code uses on macOS (macOS asks once before sharing it) |
| `%LOCALAPPDATA%\ClaudeMirror\` | `~/Library/Application Support/ClaudeMirror/` (same `settings.json` keys) |

Closing the window keeps the app running in the menu bar; quit from the menu bar panel or ⌘Q.
Settings › Data lets you point at another Claude folder, a pricing override, the `claude`
executable (GUI apps don't see your shell `PATH`; common install locations are searched), and
set the fallback token budgets.

## Install (no build)

Grab a portable archive from [Releases](../../releases): `ClaudeMirror-<version>-win-x64.zip`
for most PCs (`-win-arm64` for Surface/Qualcomm devices). Extract it anywhere and run
`ClaudeMirror.App.exe` — the .NET runtime and Windows App SDK are bundled, so there is
nothing to install and no admin rights needed. Windows may show a SmartScreen prompt
because the archive is unsigned: *More info → Run anyway*.

To start Claude Mirror with Windows: press `Win+R`, type `shell:startup`, press Enter,
and put a shortcut to `ClaudeMirror.App.exe` in the folder that opens.

## Building release archives

```powershell
# portable ZIPs (x64 + ARM64) into artifacts\portable\
installer/build-portable.ps1 -Version 0.1.0
```

Releases are cut by pushing a `v*` tag (e.g. `v0.1.0`); the
[release workflow](.github/workflows/release.yml) publishes both ZIPs and attaches
them to a GitHub Release.

An MSIX packaging path also exists (`installer/build-msix.ps1`, auto-start via
manifest StartupTask) but is **not** the shipped distribution: a self-signed MSIX
requires every user to trust the certificate with admin rights first. The portable
ZIP avoids that entirely; revisit MSIX if a real code-signing certificate shows up.

## What it shows

- **Dashboard** — leads with guidance, numbers second:
  - *This week*: how much of the weekly limit is still free vs. how much of the week
    is gone, what that allows per day, and how many of your typical days it covers
    (or that you're on pace to run out, and what daily pace keeps you under).
  - *When you work*: your busiest and quietest weekday (as % of the weekly limit),
    and when to check the meter before the reset.
  - *Unused hours*: the daily stretch where no 5-hour window is ever opened, and how
    to put it to work (a long task in its own worktree, or a scheduled `claude -p`).
  - *Fresh context*: the context size to start fresh at (100K), how many turns your
    sessions take to get there, what turns past it cost, and a "How to start fresh"
    list (hand-off file + `/clear`, focused `/compact`, subagents, Esc Esc rewind…).
  - Charts for average usage per weekday and how context grows per turn (median and
    75th percentile vs. the start-fresh line), then charts in the form that fits each:
    weekly limit used as columns with the projection, share of usage by context size
    as columns (150K+ highlighted), and the last 7 days' 5-hour windows as a timeline
    of bars, newest on top, against the 5-hour limit.
- **Breakdown** — one menu item with three tabs, *Projects*, *Sessions* and *Models*:
  usage broken down per working directory, per conversation session, and per model.
- **Limits** — the live rate-limit numbers, where they come from, and optional token
  budgets used only as a fallback.
- **Insights** — tips to use your subscription fully and spend fewer tokens:
  - *At a glance*: a colour-coded tile per number — usage (last 5 hours and 7 days
    with the *real* utilization percent and time to reset, all-time tokens, estimated
    cost) and habits (average plan capacity used, Opus share, heavy-context share,
    sessions in 30 days); token breakdowns are in the tooltips — followed by daily
    tokens over 30 days as an area chart.
  - KPI tiles (plan capacity used, this week's pace, Opus share, heavy-context share)
    and charts: weekly limit used per week with the current week's projection,
    5-hour windows with the ones near the limit highlighted, a weekday × hour heat
    map of when you work, usage by project split by model, and usage by context size.
  - Each recommendation shows the expected payoff and up to three concrete steps
    (naming your projects, weekdays and hours); the numbers behind it sit under
    **Your data**.
  - *From your usage data* (local, free): estimated weekly utilization for the past
    4 weeks (calibrated against this week's real limit percent), 5-hour windows used
    and how full they got, your working rhythm and when to start the 5-hour window,
    weekly pace vs. the reset, per-project usage, plan value vs. API list prices (pick
    your plan on the page), Opus-vs-Sonnet savings, prompt-cache rebuilds after long
    breaks, 150K+ context turns, and sessions that dominate spend.
- **Personalized tips** — Claude's own read of your usage, kept short: a one-line
  verdict, then one card per tip with a title of at most 8 words, one sentence of why,
  a small chart when the tip has data behind it (values copied from your summary), up to
  two steps and the payoff. The chart form follows the data: a meter for one number vs. a
  target, a line for change over time, ranked bars for projects or models, a donut for
  shares of a whole, columns for weekdays — Claude picks it, and older or unlabeled
  charts get one inferred from the data. The
  supporting numbers sit behind **Data**.
  - **Analyze with Claude** runs your
    installed Claude Code CLI (`claude -p`, Sonnet by default) on an aggregated summary
    of the last 30 days — counts, model/project names, timings, limit percentages,
    never conversation content. The call has no tools, skips your settings/hooks/MCP
    servers, and isn't saved as a session. It counts against your subscription
    (roughly $0.10 at API prices with Sonnet); the last result is kept in
    `%LOCALAPPDATA%\ClaudeMirror\ai-insights.json`.

### The taskbar indicator

Both limits are visible on the taskbar button itself, and as text on the taskbar:

- the **taskbar strip** — a small always-on-top chip drawn onto the taskbar just left of
  the system tray, showing `5h 24% · 7d 68%` as live text in the same colors (the
  TrafficMonitor technique; primary-display taskbar only). Click it to open the window,
  right-click to exit;
- the **taskbar icon itself is dynamic** — a dark chip with two mini progress bars,
  `5h` and `7d`, each filled to its live percent and colored independently
  (green < 70%, yellow < 90%, red beyond), redrawn whenever the limits move;
- the **progress bar** on the button highlights the driving limit with the same colors;
- the **window title** spells both out — `Claude Mirror — 5h 13% · 7d 32%` — visible as the
  taskbar label (with labels shown) and on hover.

## Where the data comes from

| Data | Source |
|---|---|
| Token usage | `~/.claude/projects/<encoded-cwd>/*.jsonl` transcripts (assistant entries with `message.usage`) |
| Rate limits (5h / weekly, reset times, severity) | **Live** from `api.anthropic.com/api/oauth/usage` using Claude Code's own OAuth credentials (same as `/usage`), fetched every 5 min; falls back to the `cachedUsageUtilization` cache in `~/.claude.json` when the API is unreachable |
| Plan tier | `~/.claude.json` → `oauthAccount.*RateLimitTier` |
| Cost | **Estimates** from a bundled `pricing.json` (USD per 1M tokens, prefix-matched per model). Not billing data; unpriced models show `n/a`. |

Details and edge cases: [docs/data-format.md](docs/data-format.md).

Token/cost analysis is fully local. The only network call is the live-limits fetch to
api.anthropic.com using Claude Code's existing credentials — no separate login, and no
credentials are ever sent anywhere else.

## Settings

`%LOCALAPPDATA%\ClaudeMirror\settings.json`:

- `FiveHourTokenBudget` / `WeeklyTokenBudget` (tokens, `0` = disabled) — fallback
  pressure only when no rate-limit cache exists.
- `PricingOverridePath` — path to a custom `pricing.json`.
- `Plan` (`Unknown` / `Pro` / `Max5x` / `Max20x`) and `InsightsModel` (`sonnet` /
  `haiku` / `opus`) — set from the AI Insights page.
- `ClaudeCliPath` — path to the `claude` executable when it isn't on `PATH`.

## Repo layout

```
docs/data-format.md          # observed Claude Code data formats
spec/fixtures/               # shared test transcripts (used by tests on both platforms)
windows/
  src/ClaudeMirror.Core/       # parsing + aggregation engine (no UI)
  src/ClaudeMirror.App/        # WinUI 3 app (taskbar window + taskbar progress overlay)
  tests/ClaudeMirror.Core.Tests/
  tools/ClaudeMirror.Cli/      # console summary
macos/
  Sources/ClaudeMirrorCore/  # Swift port of the engine (Foundation only, also builds on Linux)
  Sources/ClaudeMirror/      # SwiftUI app (window, menu bar extra, Dock icon, Settings)
  Sources/claude-mirror/     # console summary
  Tests/ClaudeMirrorCoreTests/
  scripts/build-app.sh       # .app bundle + ZIP
```

## Status & caveats

- Windows app: working, verified against real data.
- The transcript JSONL format is unofficial and unversioned; the parser is tolerant
  and fixture-tested, but Claude Code changes may surface as test failures.
- Cost figures are estimates from a bundled price table.
- macOS app: feature port of the Windows app; the core is covered by the same fixture tests.
