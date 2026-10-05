using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClaudeLens.Core;

/// <summary>Personalized tips returned by Claude, persisted so reopening the app doesn't spend usage again.</summary>
public sealed record AiInsightsResult(DateTimeOffset GeneratedAt, string Model, string Summary, IReadOnlyList<Insight> Tips, double? CostUsd);

/// <summary>
/// Asks Claude for personalized tips through the locally installed Claude Code
/// CLI (`claude -p`), so it reuses the user's existing login and subscription.
/// Only an aggregated summary (counts, model/project names, timings) is sent —
/// never transcript content. The call runs with every tool disabled, without
/// user settings/hooks/MCP servers, and without saving a session transcript
/// (which would otherwise show up in Claude Lens's own statistics).
/// </summary>
public sealed class ClaudeInsightsClient
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(4);

    public static string CachePath => Path.Combine(AppSettings.DefaultDirectory, "ai-insights.json");

    private const string Schema = """
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "tips":{"type":"array","items":{"type":"object","properties":{
            "title":{"type":"string"},
            "detail":{"type":"string"},
            "category":{"type":"string","enum":["Utilization","Cost","Habits"]},
            "impact":{"type":"string","enum":["high","medium","low"]}},
            "required":["title","detail","category","impact"]}}},
         "required":["summary","tips"]}
        """;

    private static readonly JsonSerializerOptions CacheJson = new() { WriteIndented = true };

    private readonly string? _cliPathOverride;

    public ClaudeInsightsClient(string? cliPathOverride = null) => _cliPathOverride = cliPathOverride;

    /// <summary>The claude executable: settings override, then PATH, then the default install locations.</summary>
    public string? FindClaudeExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_cliPathOverride) && File.Exists(_cliPathOverride)) return _cliPathOverride;

        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" };
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var dir in dirs)
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { } // malformed PATH entry
            }
        return null;
    }

    /// <summary>Runs the CLI with the prompt on stdin. Throws InvalidOperationException with a user-facing message on failure.</summary>
    public async Task<AiInsightsResult> RunAsync(string prompt, string model, CancellationToken ct = default)
    {
        var exe = FindClaudeExecutable()
            ?? throw new InvalidOperationException("Claude Code CLI not found. Install Claude Code, or make sure `claude` is on your PATH.");

        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // A neutral directory so no project CLAUDE.md is picked up.
            WorkingDirectory = Path.GetTempPath(),
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else
        {
            psi.FileName = exe;
        }
        foreach (var arg in new[]
        {
            "-p",
            "--model", model,
            "--tools", "",
            "--no-session-persistence",
            "--strict-mcp-config",
            "--setting-sources", "",
            "--output-format", "json",
            "--json-schema", Schema.ReplaceLineEndings(""),
        })
            psi.ArgumentList.Add(arg);
        // Launched from inside a Claude Code terminal, the child would otherwise think it is nested.
        psi.Environment.Remove("CLAUDECODE");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start Claude Code ({exe}): {ex.Message}");
        }

        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardInput.WriteAsync(prompt.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            catch (IOException) { } // exited before reading stdin; stderr explains why
            await process.WaitForExitAsync(timeout.Token);

            var output = await stdout;
            var error = await stderr;
            if (string.IsNullOrWhiteSpace(output))
                throw new InvalidOperationException($"Claude Code exited with code {process.ExitCode}: {Trim(error)}");
            return ParseCliOutput(output, model, DateTimeOffset.Now);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Claude didn't answer within {Timeout.TotalMinutes:0} minutes.");
        }
    }

    /// <summary>Parses `claude -p --output-format json` output; the schema-shaped answer is under "structured_output".</summary>
    public static AiInsightsResult ParseCliOutput(string stdout, string model, DateTimeOffset now)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(stdout);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"Unexpected output from Claude Code: {Trim(stdout)}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var resultText = root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String ? res.GetString() ?? "" : "";
            if (root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True)
                throw new InvalidOperationException($"Claude Code reported an error: {Trim(resultText)}");

            double? costUsd = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : null;

            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                return FromStructured(structured, model, now, costUsd);

            // Fallback: the model answered in plain text or as JSON inside "result".
            try
            {
                using var inner = JsonDocument.Parse(resultText);
                if (inner.RootElement.ValueKind == JsonValueKind.Object)
                    return FromStructured(inner.RootElement, model, now, costUsd);
            }
            catch (JsonException) { }
            return new AiInsightsResult(now, model, resultText.Trim(), Array.Empty<Insight>(), costUsd);
        }
    }

    private static AiInsightsResult FromStructured(JsonElement o, string model, DateTimeOffset now, double? costUsd)
    {
        var summary = Str(o, "summary") ?? "";
        var tips = new List<Insight>();
        if (o.TryGetProperty("tips", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in arr.EnumerateArray())
            {
                var title = Str(t, "title");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var impact = (Str(t, "impact") ?? "").ToLowerInvariant() switch
                {
                    "high" => InsightImpact.High,
                    "medium" => InsightImpact.Medium,
                    "low" => InsightImpact.Low,
                    _ => InsightImpact.Info,
                };
                tips.Add(new Insight(Str(t, "category") ?? "Habits", title, Str(t, "detail") ?? "", impact));
            }
        }
        return new AiInsightsResult(now, model, summary, tips, costUsd);
    }

    /// <summary>The prompt: instructions plus the aggregated usage summary.</summary>
    public static string BuildPrompt(string summaryJson) => $$"""
        You are a usage coach for a Claude Code subscriber. Below is an aggregated summary of their
        Claude Code usage over the last {{InsightsEngine.LookbackDays}} days, computed locally by the Claude Lens app
        (no conversation content). Costs are estimates at API list prices: the user pays a flat
        subscription, so treat cost as a measure of how fast they consume their 5-hour and weekly limits.

        Give 4 to 7 specific, actionable tips with two goals:
        1. Make full use of the subscription (use capacity that would otherwise expire, avoid hitting limits at bad times).
        2. Spend fewer tokens on the same work.

        Rules:
        - Ground every tip in the numbers: name the projects, models, hours, sessions or percentages involved.
        - Skip generic advice the data doesn't support, and don't just restate the "ruleFindings" — go beyond them.
        - Only mention Claude Code features that exist: /clear, /compact, /context, /model, /usage, plan mode,
          subagents, CLAUDE.md, @file references, MCP server configuration. The "opusplan" model setting uses
          Opus in plan mode and Sonnet for execution — it does not switch models automatically otherwise.
        - "summary" is 2-3 sentences on their overall usage pattern. Each tip "detail" is at most 3 sentences.
        - category: Utilization (using the plan's capacity), Cost (spending fewer tokens), or Habits (workflow).

        Usage summary (JSON):
        {{summaryJson}}
        """;

    /// <summary>Aggregated, content-free summary of the last 30 days for the prompt.</summary>
    public static string BuildUsageSummary(UsageSnapshot s, CostEstimator cost, SubscriptionPlan plan, IReadOnlyList<Insight> ruleFindings)
    {
        var now = s.AsOf;
        var recent = s.Records.Where(r => r.Timestamp >= now.AddDays(-InsightsEngine.LookbackDays)).OrderBy(r => r.Timestamp).ToList();
        double Cost(IEnumerable<UsageRecord> rs) => Math.Round(rs.Sum(r => cost.EstimateCost(r) ?? 0), 2);
        static string Project(UsageRecord r) =>
            TranscriptLoader.FriendlyName(r.SessionCwd ?? TranscriptLoader.DecodeProjectFolder(r.ProjectFolder));
        var total = Math.Max(0.01, Cost(recent));
        var rl = s.RateLimits;

        var summary = new
        {
            asOf = now.ToLocalTime().ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture),
            plan = Plans.Label(plan),
            planMonthlyUsd = Plans.MonthlyUsd(plan),
            rateLimits = rl is null ? null : new
            {
                fiveHourPercent = rl.EffectiveFiveHourPercent,
                fiveHourResetsAt = Local(rl.FiveHour?.ResetsAt ?? rl.Limits.FirstOrDefault(l => l.Kind is "session" or "five_hour")?.ResetsAt),
                weeklyPercent = rl.EffectiveSevenDayPercent,
                weeklyResetsAt = Local(rl.SevenDay?.ResetsAt ?? rl.Limits.FirstOrDefault(l => l.Group == "weekly" || l.Kind == "weekly_all")?.ResetsAt),
            },
            last30Days = new
            {
                turns = recent.Count,
                sessions = recent.Select(r => r.SessionId).Distinct().Count(),
                activeDays = recent.Select(r => r.Timestamp.ToLocalTime().Date).Distinct().Count(),
                inputTokens = recent.Sum(r => r.InputTokens),
                outputTokens = recent.Sum(r => r.OutputTokens),
                cacheWriteTokens = recent.Sum(r => r.CacheCreationTokens),
                cacheReadTokens = recent.Sum(r => r.CacheReadTokens),
                apiEquivalentUsd = Cost(recent),
            },
            models = recent.GroupBy(r => r.Model).Select(g => new
            {
                model = g.Key,
                turns = g.Count(),
                usd = Cost(g),
                share = Math.Round(Cost(g) / total, 3),
            }).OrderByDescending(m => m.usd).ToList(),
            projects = recent.GroupBy(Project).Select(g => new
            {
                name = g.Key,
                sessions = g.Select(r => r.SessionId).Distinct().Count(),
                turns = g.Count(),
                usd = Cost(g),
            }).OrderByDescending(p => p.usd).Take(8).ToList(),
            topSessions = recent.GroupBy(r => r.SessionId).Select(g => new
            {
                project = Project(g.First()),
                started = g.First().Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                durationMinutes = (int)(g.Last().Timestamp - g.First().Timestamp).TotalMinutes,
                turns = g.Count(),
                models = g.Select(r => r.Model).Distinct().ToList(),
                usd = Cost(g),
                avgContextTokens = (long)g.Average(InsightsEngine.ContextTokens),
                maxContextTokens = g.Max(InsightsEngine.ContextTokens),
            }).OrderByDescending(x => x.usd).Take(10).ToList(),
            dailyLast14 = Enumerable.Range(0, 14).Select(i => now.ToLocalTime().Date.AddDays(-13 + i)).Select(d =>
            {
                var day = recent.Where(r => r.Timestamp.ToLocalTime().Date == d).ToList();
                return new { date = d.ToString("MM-dd ddd", CultureInfo.InvariantCulture), turns = day.Count, usd = Cost(day) };
            }).ToList(),
            turnsByLocalHour = Enumerable.Range(0, 24).Select(h => recent.Count(r => r.Timestamp.ToLocalTime().Hour == h)).ToList(),
            contextSizeTurns = new
            {
                under50k = recent.Count(r => InsightsEngine.ContextTokens(r) < 50_000),
                from50kTo150k = recent.Count(r => InsightsEngine.ContextTokens(r) is >= 50_000 and < InsightsEngine.LargeContextTokens),
                over150k = recent.Count(r => InsightsEngine.ContextTokens(r) >= InsightsEngine.LargeContextTokens),
            },
            ruleFindings = ruleFindings.Select(i => i.Title).ToList(),
        };
        return JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = false });
    }

    public static AiInsightsResult? LoadCached(string? path = null)
    {
        path ??= CachePath;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AiInsightsResult>(File.ReadAllText(path), CacheJson) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    public static void SaveCached(AiInsightsResult result, string? path = null)
    {
        path ??= CachePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(result, CacheJson));
    }

    private static string? Local(DateTimeOffset? t) =>
        t?.ToLocalTime().ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture);

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string Trim(string s)
    {
        s = s.Trim();
        return s.Length > 400 ? s[..400] + "…" : s.Length == 0 ? "(no output)" : s;
    }
}
