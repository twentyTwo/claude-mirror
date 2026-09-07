# Claude Lens

A native Windows (WinUI 3) desktop app that shows your **Claude Code usage**: real
rate-limit status (5-hour and weekly windows, straight from Claude Code's own cache),
token usage per day / project / model / session, and estimated cost — with a colored
usage indicator drawn directly on the **taskbar button** (green → yellow → red).

A macOS (SwiftUI) sibling app is planned; `macos/` currently holds only a parked
skeleton (package manifest + pricing table).

## Quick start (Windows)

Prerequisites: [.NET SDK 10](https://dotnet.microsoft.com/download) (or VS 2022 with
the Windows App SDK workload) on Windows 10 17763+ / Windows 11.

```powershell
# run the app
dotnet run --project windows/src/ClaudeLens.App

# run the tests (43)
dotnet test windows/tests/ClaudeLens.Core.Tests

# quick CLI summary of your usage (same engine as the app)
dotnet run --project windows/tools/ClaudeLens.Cli
```

`dotnet run` launches the app unpackaged-with-identity (debug). Closing the window
hides it to the background — the taskbar usage strip stays live; right-click the strip
to exit. The window auto-refreshes every 60 seconds.

## What it shows

- **Dashboard** — last-5-hours and last-7-days windows with the *real* utilization
  percent and reset times, all-time totals, estimated cost, and a 30-day daily chart.
- **Projects / Models / Sessions** — usage broken down per working directory, per
  model, and per conversation session.
- **Limits** — the live rate-limit numbers, where they come from, and optional token
  budgets used only as a fallback.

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
- the **window title** spells both out — `Claude Lens — 5h 13% · 7d 32%` — visible as the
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

`%LOCALAPPDATA%\ClaudeLens\settings.json`:

- `FiveHourTokenBudget` / `WeeklyTokenBudget` (tokens, `0` = disabled) — fallback
  pressure only when no rate-limit cache exists.
- `PricingOverridePath` — path to a custom `pricing.json`.

## Repo layout

```
docs/data-format.md          # observed Claude Code data formats
spec/fixtures/               # shared test transcripts (used by tests on both platforms)
windows/
  src/ClaudeLens.Core/       # parsing + aggregation engine (no UI)
  src/ClaudeLens.App/        # WinUI 3 app (taskbar window + taskbar progress overlay)
  tests/ClaudeLens.Core.Tests/
  tools/ClaudeLens.Cli/      # console summary
macos/                       # parked skeleton — Swift package manifest + pricing table
```

## Status & caveats

- Windows app: working, verified against real data.
- The transcript JSONL format is unofficial and unversioned; the parser is tolerant
  and fixture-tested, but Claude Code changes may surface as test failures.
- Cost figures are estimates from a bundled price table.
- macOS app: not yet implemented.
