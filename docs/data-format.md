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
`~/.claude/.credentials.json` — on macOS usually the login-keychain generic password
`Claude Code-credentials` instead, holding the same JSON — (`claudeAiOauth.accessToken` / `refreshToken`; expired tokens
are re-read or refreshed via `POST https://console.anthropic.com/v1/oauth/token`). The local
cache is the fallback when the API is unreachable. Note the live payload writes `utilization`
as a float and may carry percents only in `limits[]`, so parsers must accept both. The driving limit
is the `limits[]` entry with `is_active: true`, falling back to the highest
percent. The cache refreshes whenever Claude Code runs, so the app displays the
cache age. Anthropic plans have a 5-hour session limit and a 7-day weekly limit
(there is no daily limit).

For machines without this cache, the app falls back to comparing local
transcript tokens in the same two windows against user-configured budgets.

`~/.claude.json` also stores `oauthAccount.userRateLimitTier` /
`oauthAccount.organizationRateLimitTier` (tier names), shown as context.

## Fixtures

`spec/fixtures/projects/...` contains sanitized sample transcripts used by the
test suites of both platform apps. They intentionally include a malformed
line, a sidechain entry, an unknown model, and an assistant line without a
usage block to lock in the tolerant-parsing behavior.
