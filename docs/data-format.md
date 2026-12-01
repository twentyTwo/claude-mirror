# Claude Code local data format (as observed)

This document describes the local Claude Code files Claude Mirror reads. The format
is **unofficial and unversioned** — Claude Code may change it at any time. The
parsers in both apps are therefore tolerant: unknown fields are ignored, and
lines that fail to parse are skipped (counted, not fatal).

## Transcripts

Location: `~/.claude/projects/<encoded-cwd>/<sessionId>.jsonl`
(`%USERPROFILE%\.claude\projects\...` on Windows).

Each line is one JSON object. Only lines with `type == "assistant"` AND a
`message.usage` object carry usage data; everything else (`user`,
`queue-operation`, `bridge-session`, `attachment`, `system`, …) is skipped.

Fields read from an assistant line:

| Field | Meaning |
|---|---|
| `timestamp` | ISO-8601 UTC, e.g. `2026-09-01T09:05:00.000Z` |
| `sessionId` | UUID of the conversation session (also the file name) |
| `uuid` | Unique id of the message; used to de-duplicate replayed lines |
| `cwd` | Absolute working directory of the session — the authoritative project path |
| `message.model` | Model id, e.g. `claude-opus-5`, `claude-sonnet-5`, `claude-haiku-5` |
| `message.usage.input_tokens` | Non-cached input tokens |
| `message.usage.output_tokens` | Output tokens (thinking tokens are a subset, via `output_tokens_details.thinking_tokens` — never added separately) |
| `message.usage.cache_creation_input_tokens` | Tokens written to the prompt cache |
| `message.usage.cache_read_input_tokens` | Tokens read from the prompt cache |

`TotalTokens` per record = input + output + cache_creation + cache_read.

### Encoded project folder names

Folder names encode the session cwd, e.g. `D--Repositories-agentic-pipeline`
for `D:\Repositories\agentic-pipeline`. Decoding is ambiguous when a path
segment itself contains `-`, so the `cwd` field inside each line is the
authoritative source; the folder name is only a display fallback.

### De-duplication

The same message may appear more than once when a session is resumed or synced.
Records are de-duplicated on `(sessionId, uuid)`.

## Cost estimation

Costs are **estimates** computed from `pricing.json` ($ per 1M tokens,
bundle per model family matched by longest id prefix). They are not billing
data. Models missing from the table show token totals but no cost.

## Rate limits

Claude Code fetches the real rate-limit state (the numbers behind `/usage`) from
Anthropic's API and **caches it locally** in `~/.claude.json` under
`cachedUsageUtilization`:

```
cachedUsageUtilization: {
  fetchedAtMs: <epoch ms when Claude Code last refreshed it>,
  utilization: {
    five_hour:  { utilization: <percent>, resets_at: <ISO-8601>, limit_dollars, used_dollars, remaining_dollars, locked_reason },
    seven_day:  { utilization: <percent>, resets_at: <ISO-8601>, ... },
    limits: [ { kind: "session"|"weekly_all"|..., percent, severity: "normal"|"warning"|"critical"|..., resets_at, is_active }, ... ],
    spend: { ... usage-credit info ... }
  }
}
```

Claude Mirror prefers fetching the same payload live from
`GET https://api.anthropic.com/api/oauth/usage` with `Authorization: Bearer <token>` and
`anthropic-beta: oauth-2025-04-20`, reusing the OAuth credentials Claude Code stores in
`~/.claude/.credentials.json` (`claudeAiOauth.accessToken` / `refreshToken`). The access
token lasts 8 hours, so it has usually expired when the app starts at logon, before Claude
Code runs. An expired token is renewed exactly as Claude Code renews it, so the two share one
sign-in:

- `POST https://platform.claude.com/v1/oauth/token` with JSON `grant_type: "refresh_token"`,
  `refresh_token`, `client_id: "9d1c250a-e61b-44d9-88ed-5944d1962f5e"` (Claude Code's client;
  without it the endpoint answers 400 "Invalid request format") and `scope` (the stored
  `scopes`, space-separated).
- Only while holding Claude Code's refresh lock: the directories `~/.claude/.oauth_refresh.lock`
  and the legacy `~/.claude.lock`, created exclusively (proper-lockfile style, abandoned after
  60 s without an mtime update). Under the lock the file is re-read first; if Claude Code has
  already renewed, its token is used instead.
- The response's `access_token`, rotated `refresh_token`, `expires_in` and
  `refresh_token_expires_in` are written back (compare-and-swap: only if the stored refresh
  token is still the one spent), keeping every other field in the file.

Note the live payload writes `utilization` as a float and may carry percents only in
`limits[]`, so parsers must accept both. The driving limit is the `limits[]` entry with
`is_active: true`, falling back to the highest percent. Anthropic plans have a 5-hour
session limit and a 7-day weekly limit (there is no daily limit).

The usage endpoint is rate-limited and answers `429` ("Rate limited. Please try again
later.") when polled too often; the limit appears to be shared by everything using the same
sign-in. After a 429 the app waits 1, 2, 4, 8, then 15 minutes before asking again. The last
successful reading is saved to `%LOCALAPPDATA%\ClaudeMirror\live-limits.json`, so a restart
starts from it.

In practice `cachedUsageUtilization` is not refreshed on every Claude Code run and can be
days old. A fresher source is the **usage-band plugin**: Claude Code hands rate limits to
plugins with every API response, and the plugin saves the latest to
`~/.claude/plugins/store/usage-band_<install id>.json`:

```
{ "limits": [ { "kind": "five_hour", "percentUsed": 23, "resetsAt": "<ISO-8601>" },
              { "kind": "seven_day", "percentUsed": 30, "resetsAt": "<ISO-8601>" } ] }
```

The file has no timestamp, so its last-write time is the reading's time. The app reads the
newest `usage-band_*.json` (the install id can change), and calls the usage endpoint only when
that reading is over 10 minutes old or a reset has passed since it.

Of the three readings — plugin, live fetch, Claude Code's cache — the newest wins, and the app
shows which one and how old it is. A window whose reset time has passed since the reading has
an **unknown** percent until the next reading: it restarted at 0%, but anything used since is
not in the data, so showing 0% would claim a free window. The weekly reset rolls forward by
7 days; a new 5-hour window only starts on the next message, so its reset is unknown too.

For machines without this cache, the app falls back to comparing local
transcript tokens in the same two windows against user-configured budgets.

`~/.claude.json` also stores `oauthAccount.userRateLimitTier` /
`oauthAccount.organizationRateLimitTier` (tier names), shown as context.

## Fixtures

`spec/fixtures/projects/...` contains sanitized sample transcripts used by the
test suites of both platform apps. They intentionally include a malformed
line, a sidechain entry, an unknown model, and an assistant line without a
usage block to lock in the tolerant-parsing behavior.
