using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>Personalized tips returned by Claude, persisted so reopening the app doesn't spend usage again.</summary>
public sealed record AiInsightsResult(DateTimeOffset GeneratedAt, string Model, string Summary, IReadOnlyList<Insight> Tips, double? CostUsd)
{
    /// <summary>Tips quote "this week" figures, so they go stale when the week resets (or after 7 days without limit data).</summary>
    public bool IsStale(DateTimeOffset now, DateTimeOffset? weeklyResetsAt) =>
        weeklyResetsAt is { } reset
            ? GeneratedAt < UsageProfile.WeekStart(now, reset)
            : now - GeneratedAt > UsageProfile.Week;
}

/// <summary>
/// Asks Claude for personalized tips through the locally installed Claude Code
/// CLI (`claude -p`), so it reuses the user's existing login and subscription.
/// Only an aggregated summary (counts, model/project names, timings) is sent —
/// never transcript content. The call runs with every tool disabled, without
/// user settings/hooks/MCP servers, and without saving a session transcript
/// (which would otherwise show up in Claude Mirror's own statistics).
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
            "why":{"type":"string"},
            "evidence":{"type":"array","items":{"type":"string"}},
            "actions":{"type":"array","items":{"type":"string"}},
            "expected":{"type":"string"},
            "category":{"type":"string","enum":["Utilization","Cost","Habits"]},
            "impact":{"type":"string","enum":["high","medium","low"]},
            "chart":{"type":"object","properties":{
              "kind":{"type":"string","enum":["line","bars","column","donut","meter"]},
              "title":{"type":"string"},
              "unit":{"type":"string"},
              "labels":{"type":"array","items":{"type":"string"}},
              "values":{"type":"array","items":{"type":"number"}},
              "target":{"type":"number"}},
              "required":["title","unit","labels","values"]}},
            "required":["title","why","evidence","actions","expected","category","impact"]}}},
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
                tips.Add(new Insight(Str(t, "category") ?? "Habits", title, Str(t, "why") ?? Str(t, "detail") ?? "", impact)
                {
                    Evidence = StrArray(t, "evidence"),
                    Actions = StrArray(t, "actions"),
                    Expected = Str(t, "expected") is { Length: > 0 } e ? e : null,
                    Chart = t.TryGetProperty("chart", out var ch) ? ParseChart(ch) : null,
                });
            }
        }
        return new AiInsightsResult(now, model, summary, tips, costUsd);
    }

    /// <summary>A usable chart: 1-12 values with matching labels (a single value needs a target); anything else is dropped.</summary>
    private static TipChart? ParseChart(JsonElement c)
    {
        if (c.ValueKind != JsonValueKind.Object) return null;
        var labels = StrArray(c, "labels");
        var values = c.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToList()
            : new List<double>();
        if (labels.Count != values.Count || labels.Count is < 1 or > 12 || values.Any(x => !double.IsFinite(x))) return null;
        double? target = c.TryGetProperty("target", out var tg) && tg.ValueKind == JsonValueKind.Number && double.IsFinite(tg.GetDouble()) ? tg.GetDouble() : null;
        if (labels.Count == 1 && target is null) return null; // a lone number needs something to compare against
        return new TipChart(Str(c, "title") ?? "", Str(c, "unit") ?? "", labels, values, target) { Kind = TipCharts.Parse(Str(c, "kind")) };
    }

    /// <summary>The prompt: instructions plus the aggregated usage summary.</summary>
    public static string BuildPrompt(string summaryJson) => $$"""
        You are a usage coach for a Claude Code subscriber. Below is an aggregated summary of their
        Claude Code usage, computed locally by the Claude Mirror app (no conversation content).
        Costs are estimates at API list prices: the user pays a flat subscription, so treat cost as
        a measure of how fast they consume their 5-hour and weekly limits. "estPercent" values are
        estimates calibrated against the current window's real limit percentage.

        Their main goal: get the MAXIMUM value out of the subscription. That means using the capacity
        they pay for (weekly capacity that would otherwise expire, underused 5-hour windows, idle days)
        without getting locked out at bad times. Second goal: spend fewer tokens on the same work.

        Give 4 to 6 tips. Be brief: the user scans these on a dashboard card, so every word must earn
        its place. No filler, no restating the title. Plain text only (no markdown).
        For each tip:
        - "title": the advice itself in at most 8 words, e.g. "Use the 56% left before Fri 18:00".
        - "why": one sentence, at most 15 words.
        - "evidence": 1-2 facts, at most 10 words each, quoted from the data. Every number must come
          from the summary; never invent figures.
        - "actions": 1-2 steps, at most 15 words each, tailored to their schedule and projects
          ("Thu 19:00: run /usage; under 70%, start a test pass in bolo"). Exact commands where relevant.
        - "expected": the payoff in at most 10 words, quantified where possible.
        - "chart" (include it whenever numbers make the point faster than words). Values are copied
          from the summary, never computed. Pick "kind" by what the numbers show, and use different
          kinds across tips where the data allows — a page of identical bar charts is hard to scan:
            "meter": ONE value against a target or limit (labels: 1 item, "target" required), e.g. this
                     week's weeklyPercent vs 100, or a project's avg context vs the 100K fresh-context point.
            "line": change over time, 3-12 points in time order (weeks, days, hours).
            "donut": parts of one whole, 2-6 slices that add up (shares of usage by model or project).
            "bars": a ranking of named things (projects, models, sessions), largest first.
            "column": a few short categories side by side (weekdays).
          "unit" is a short suffix like "%", "turns", "tok" or "$". "target" is an optional reference line
          or the meter's goal. Short labels ("Mon", "Sep 18", "bolo").
        At least half the tips should be about utilization (category "Utilization").

        Rules:
        - Go beyond the "ruleFindings" (already shown to the user); don't just restate them.
        - Only mention Claude Code features that exist: /clear, /compact, /context, /model, /usage, plan mode,
          subagents, CLAUDE.md, @file references, MCP server configuration, git worktrees for parallel sessions.
          The "opusplan" model setting uses Opus in plan mode and Sonnet for execution.
        - The 5-hour window starts with the first message after the previous window expired.
        - The prompt cache expires after about an hour without activity, independent of the 5-hour window.
        - contextSizeTurns counts turns; "share of usage" figures are cost-weighted. Don't mix the two.
        - "summary": at most 2 short sentences (35 words): how much of the plan they use and the single biggest opportunity.
        - category: Utilization, Cost or Habits. impact: high, medium or low.

        Usage summary (JSON):
        {{summaryJson}}
        """;

    /// <summary>Aggregated, content-free summary for the prompt.</summary>
    public static string BuildUsageSummary(UsageSnapshot s, CostEstimator cost, SubscriptionPlan plan, IReadOnlyList<Insight> ruleFindings) =>
        BuildUsageSummary(UsageProfile.Build(s, cost), cost, plan, ruleFindings);

    public static string BuildUsageSummary(UsageProfile p, CostEstimator cost, SubscriptionPlan plan, IReadOnlyList<Insight> ruleFindings)
    {
        var recent = p.Recent;
        double Cost(IEnumerable<UsageRecord> rs) => Math.Round(rs.Sum(r => cost.EstimateCost(r) ?? 0), 2);
        var total = Math.Max(0.01, p.RecentCostUsd);
        static string D(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture);
        static double? R(double? v) => v is { } x ? Math.Round(x, 1) : null;

        var summary = new
        {
            asOf = D(p.AsOf),
            plan = Plans.Label(plan),
            planMonthlyUsd = Plans.MonthlyUsd(plan),
            limitsNow = new
            {
                fiveHourPercent = p.FiveHourPercent,
                fiveHourResetsAt = p.FiveHourResetsAt is { } f ? D(f) : null,
                weeklyPercent = p.WeeklyPercent,
                weeklyResetsAt = p.WeeklyResetsAt is { } w ? D(w) : null,
            },
            weeklyHistory = p.Weeks.Select(w => new
            {
                start = D(w.Start),
                end = D(w.End),
                current = w.IsCurrent,
                usd = Math.Round(w.CostUsd, 2),
                estPercent = R(w.EstimatedPercent),
            }).ToList(),
            fiveHourWindowsLast30Days = p.FiveHourBlocks.Select(b => new
            {
                start = D(b.Start),
                turns = b.Turns,
                usd = Math.Round(b.CostUsd, 2),
                estPercent = R(b.EstimatedPercent),
            }).ToList(),
            rhythm = new
            {
                turnsByLocalHour = p.TurnsByHour,
                turnsByWeekdayMonFirst = p.TurnsByWeekday,
                activeDaysLast30 = p.ActiveDays,
                idleDaysLast30 = p.IdleDays,
                commonStretchStartHour = p.CommonStartHour,
                avgStretchHours = Math.Round(p.AvgStretchHours, 1),
                stretches = p.Stretches,
            },
            last30Days = new
            {
                turns = recent.Count,
                sessions = recent.Select(r => r.SessionId).Distinct().Count(),
                inputTokens = recent.Sum(r => r.InputTokens),
                outputTokens = recent.Sum(r => r.OutputTokens),
                cacheWriteTokens = recent.Sum(r => r.CacheCreationTokens),
                cacheReadTokens = recent.Sum(r => r.CacheReadTokens),
                apiEquivalentUsd = Math.Round(p.RecentCostUsd, 2),
            },
            models = recent.GroupBy(r => r.Model).Select(g => new
            {
                model = g.Key,
                turns = g.Count(),
                usd = Cost(g),
                share = Math.Round(Cost(g) / total, 3),
            }).OrderByDescending(m => m.usd).ToList(),
            projects = p.Projects.Take(8).Select(x => new
            {
                name = x.Name,
                sessions = x.Sessions,
                turns = x.Turns,
                usd = Math.Round(x.CostUsd, 2),
                share = Math.Round(x.Share, 3),
                opusShare = Math.Round(x.OpusShare, 2),
                avgContextTokens = x.AvgContextTokens,
                peakContextTokens = x.PeakContextTokens,
            }).ToList(),
            topSessions = recent.GroupBy(r => r.SessionId).Select(g => new
            {
                project = UsageProfile.ProjectName(g.First()),
                started = D(g.First().Timestamp),
                durationMinutes = (int)(g.Last().Timestamp - g.First().Timestamp).TotalMinutes,
                turns = g.Count(),
                models = g.Select(r => r.Model).Distinct().ToList(),
                usd = Cost(g),
                avgContextTokens = (long)g.Average(UsageProfile.ContextTokens),
                maxContextTokens = g.Max(UsageProfile.ContextTokens),
            }).OrderByDescending(x => x.usd).Take(10).ToList(),
            contextSizeTurns = new
            {
                under50k = recent.Count(r => UsageProfile.ContextTokens(r) < 50_000),
                from50kTo150k = recent.Count(r => UsageProfile.ContextTokens(r) is >= 50_000 and < InsightsEngine.LargeContextTokens),
                over150k = recent.Count(r => UsageProfile.ContextTokens(r) >= InsightsEngine.LargeContextTokens),
            },
            companion = Companion(CoachEngine.Build(p, cost)),
            ruleFindings = ruleFindings.Select(i => i.Title).ToList(),
        };
        return JsonSerializer.Serialize(summary);
    }

    private static object Companion(CoachReport c) => new
    {
        weekdayAvgMonFirst = c.Weekdays?.Days.Select(d => new { day = d.Label, estPercentOfWeek = d.AvgPercent is { } x ? Math.Round(x, 1) : (double?)null, shareOfUsage = Math.Round(d.Share, 3) }).ToList(),
        idleHours = c.Quiet is { } q ? new { fromHour = q.StartHour, hours = q.Hours, fiveHourWindowsPerActiveDay = Math.Round(q.WindowsPerActiveDay, 1) } : null,
        freshContext = c.Context is { } x ? new
        {
            freshAtTokens = x.FreshAtTokens,
            medianTurnsToReach = x.MedianTurnsToFresh,
            turnPastVsUnder50kCostRatio = x.CostMultiplier is { } m ? Math.Round(m, 1) : (double?)null,
            sessionsPast = x.SessionsPastFresh,
            shareOfUsagePast = Math.Round(x.ShareOfUsagePastFresh, 3),
        } : null,
    };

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

    private static IReadOnlyList<string> StrArray(JsonElement o, string name) =>
        o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length > 0).ToList()
            : Array.Empty<string>();

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string Trim(string s)
    {
        s = s.Trim();
        return s.Length > 400 ? s[..400] + "…" : s.Length == 0 ? "(no output)" : s;
    }
}
