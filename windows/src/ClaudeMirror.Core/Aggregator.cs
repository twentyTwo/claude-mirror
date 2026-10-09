using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>Turns raw records into all rollups the UI shows.</summary>
public static class Aggregator
{
    public static UsageSnapshot Build(
        IReadOnlyList<UsageRecord> records,
        DateTimeOffset now,
        CostEstimator cost,
        string? userRateLimitTier = null,
        string? organizationRateLimitTier = null,
        TimeZoneInfo? timeZone = null,
        RateLimitInfo? rateLimits = null,
        IReadOnlyDictionary<string, string>? sessionTitles = null)
    {
        timeZone ??= TimeZoneInfo.Local;
        var daily = new Dictionary<DateTime, List<UsageRecord>>();
        var projects = new Dictionary<string, List<UsageRecord>>(StringComparer.OrdinalIgnoreCase);
        var projectDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, List<UsageRecord>>(StringComparer.OrdinalIgnoreCase);
        var sessions = new Dictionary<string, List<UsageRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in records)
        {
            Add(daily, TimeZoneInfo.ConvertTime(r.Timestamp, timeZone).Date, r);
            Add(models, r.Model, r);
            Add(projects, ProjectKey(r, projectDisplay), r);
            Add(sessions, r.SessionId, r);
        }

        var dailyUsage = daily
            .Select(kv => { var t = TotalsOf(kv.Value, cost); return new DailyUsage(kv.Key, t.Totals, t.Cost, t.Unknown); })
            .OrderBy(d => d.Date)
            .ToList();

        var projectUsage = projects
            .Select(kv =>
            {
                var t = TotalsOf(kv.Value, cost);
                var full = projectDisplay.TryGetValue(kv.Key, out var p) ? p : kv.Key;
                return new ProjectUsage(
                    DisplayName: TranscriptLoader.FriendlyName(full),
                    FullPath: full,
                    Totals: t.Totals,
                    EstimatedCostUsd: t.Cost,
                    HasUnknownCost: t.Unknown,
                    Sessions: kv.Value.Select(r => r.SessionId).Distinct().Count(),
                    LastUsed: kv.Value.Max(r => r.Timestamp));
            })
            .OrderByDescending(p => p.Totals.Total)
            .ToList();

        var modelUsage = models
            .Select(kv => { var t = TotalsOf(kv.Value, cost); return new ModelUsage(kv.Key, t.Totals, t.Cost, t.Unknown); })
            .OrderByDescending(m => m.Totals.Total)
            .ToList();

        var sessionUsage = sessions
            .Select(kv =>
            {
                var t = TotalsOf(kv.Value, cost);
                var full = ProjectPathOf(kv.Value);
                return new SessionSummary(
                    SessionId: kv.Key,
                    ProjectDisplayName: TranscriptLoader.FriendlyName(full),
                    StartedAt: kv.Value.Min(r => r.Timestamp),
                    EndedAt: kv.Value.Max(r => r.Timestamp),
                    Messages: kv.Value.Count,
                    Totals: t.Totals,
                    EstimatedCostUsd: t.Cost,
                    HasUnknownCost: t.Unknown)
                {
                    Title = sessionTitles is not null && sessionTitles.TryGetValue(kv.Key, out var title) ? title : null,
                    ProjectFullPath = full,
                    GitBranch = kv.Value.LastOrDefault(r => r.GitBranch is not null)?.GitBranch,
                    PrimaryModel = kv.Value.Where(r => !r.Model.StartsWith('<'))
                        .GroupBy(r => r.Model).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "",
                    ToolCalls = kv.Value.Sum(r => r.ToolCalls),
                    PeakContextTokens = kv.Value.Max(r => r.InputTokens + r.CacheReadTokens + r.CacheCreationTokens),
                };
            })
            .OrderByDescending(s => s.StartedAt)
            .ToList();

        var grand = TotalsOf(records, cost);
        var fiveHour = Window(records, now.AddHours(-5), "Last 5 hours", cost);
        var sevenDay = Window(records, now.AddDays(-7), "Last 7 days", cost);

        return new UsageSnapshot(
            AsOf: now,
            Records: records,
            Daily: dailyUsage,
            Projects: projectUsage,
            Models: modelUsage,
            Sessions: sessionUsage,
            FiveHourWindow: fiveHour,
            SevenDayWindow: sevenDay,
            GrandTotal: grand.Totals,
            TotalEstimatedCostUsd: grand.Cost,
            HasUnknownCost: grand.Unknown,
            UserRateLimitTier: userRateLimitTier,
            OrganizationRateLimitTier: organizationRateLimitTier,
            RateLimits: rateLimits);
    }

    private static WindowUsage Window(IReadOnlyList<UsageRecord> records, DateTimeOffset from, string label, CostEstimator cost)
    {
        var inWindow = records.Where(r => r.Timestamp >= from).ToList();
        var t = TotalsOf(inWindow, cost);
        return new WindowUsage(label, from, t.Totals, t.Cost, t.Unknown);
    }

    private static (UsageTotals Totals, double Cost, bool Unknown) TotalsOf(IReadOnlyList<UsageRecord> records, CostEstimator cost)
    {
        var totals = UsageTotals.Zero;
        double sum = 0;
        var unknown = false;
        foreach (var r in records)
        {
            totals += new UsageTotals(r.InputTokens, r.OutputTokens, r.CacheCreationTokens, r.CacheReadTokens);
            var c = cost.EstimateCost(r);
            if (c is null) unknown = true; else sum += c.Value;
        }
        return (totals, sum, unknown);
    }

    private static string ProjectKey(UsageRecord r, Dictionary<string, string> display)
    {
        // The record's cwd is authoritative; the encoded folder name is only a fallback.
        if (!string.IsNullOrEmpty(r.SessionCwd))
        {
            var normalized = NormalizePath(r.SessionCwd);
            display.TryAdd(normalized, r.SessionCwd);
            return normalized;
        }
        var decoded = TranscriptLoader.DecodeProjectFolder(r.ProjectFolder);
        var normalizedFallback = NormalizePath(decoded);
        display.TryAdd(normalizedFallback, decoded);
        return normalizedFallback;
    }

    private static string NormalizePath(string path) =>
        path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();

    private static string ProjectPathOf(IReadOnlyList<UsageRecord> records) =>
        records.FirstOrDefault(r => !string.IsNullOrEmpty(r.SessionCwd))?.SessionCwd
        ?? TranscriptLoader.DecodeProjectFolder(records[0].ProjectFolder);

    private static void Add<TKey>(Dictionary<TKey, List<UsageRecord>> map, TKey key, UsageRecord record) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<UsageRecord>();
        list.Add(record);
    }

    /// <summary>Reads the rate-limit tier names from ~/.claude.json (tier names only — the live percentage is not stored locally). They live under "oauthAccount".</summary>
    public static (string? User, string? Org) ReadRateLimitTiers(string homeDirectory)
    {
        var path = Path.Combine(homeDirectory, ".claude.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            // Observed under "oauthAccount"; also check the root as a fallback.
            var containers = new List<JsonElement>();
            if (root.TryGetProperty("oauthAccount", out var oauth) && oauth.ValueKind == JsonValueKind.Object)
                containers.Add(oauth);
            containers.Add(root);

            string? Read(string name)
            {
                foreach (var c in containers)
                    if (c.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
                        return el.GetString();
                return null;
            }
            return (Read("userRateLimitTier"), Read("organizationRateLimitTier"));
        }
        catch
        {
            return (null, null);
        }
    }
}
