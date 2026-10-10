namespace ClaudeMirror.Core;

/// <summary>One 7-day limit window; EstimatedPercent is calibrated against the current window's real percent.</summary>
public sealed record WeekEstimate(DateTimeOffset Start, DateTimeOffset End, double CostUsd, double? EstimatedPercent, bool IsCurrent);

/// <summary>A 5-hour usage window as Claude opens them: it starts with the first message after the previous one expired.</summary>
public sealed record WindowBlock(DateTimeOffset Start, int Turns, double CostUsd, double? EstimatedPercent);

public sealed record ProjectProfile(
    string Name, int Sessions, int Turns, double CostUsd, double Share, double OpusShare, long AvgContextTokens, long PeakContextTokens)
{
    public double SonnetShare { get; init; }
}

/// <summary>Turns whose context (input + cache) falls in [MinTokens, MaxTokens), with their share of usage.</summary>
public sealed record ContextBucket(string Label, long MinTokens, long MaxTokens, int Turns, double CostUsd, double Share);

/// <summary>
/// Derived usage statistics shared by the rule-based insights and the summary sent
/// to Claude: calibrated weekly/5-hour utilization history, working rhythm and a
/// per-project profile. Costs are API list-price estimates and serve as the proxy
/// for limit consumption: the cost spent in a window divided by its real percent
/// gives "dollars per percent", which converts other windows to percents. Remembered
/// readings (<see cref="Calibration"/>) are preferred; the current window is the fallback.
/// </summary>
public sealed class UsageProfile
{
    public const int LookbackDays = 30;
    public static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);
    /// <summary>A pause this long ends a "work stretch".</summary>
    public static readonly TimeSpan StretchGap = TimeSpan.FromHours(2);
    /// <summary>Below this real percent the reading is too coarse to scale other windows from.</summary>
    public const int MinCalibrationPercent = 3;
    public const long LargeContextTokens = 150_000;

    private static readonly (string Label, long Min, long Max)[] Buckets =
    [
        ("<50K", 0, 50_000),
        ("50–150K", 50_000, 150_000),
        ("150–300K", 150_000, 300_000),
        ("300–500K", 300_000, 500_000),
        ("500K+", 500_000, long.MaxValue),
    ];

    public required DateTimeOffset AsOf { get; init; }
    /// <summary>Last 30 days, oldest first.</summary>
    public required IReadOnlyList<UsageRecord> Recent { get; init; }
    public required double RecentCostUsd { get; init; }

    public int? WeeklyPercent { get; init; }
    public DateTimeOffset? WeeklyResetsAt { get; init; }
    public int? FiveHourPercent { get; init; }
    public DateTimeOffset? FiveHourResetsAt { get; init; }

    /// <summary>Up to 4 completed weeks plus the current one, oldest first (empty without weekly limit data).</summary>
    public required IReadOnlyList<WeekEstimate> Weeks { get; init; }
    /// <summary>API-price dollars per percent of the weekly limit, calibrated on the current week (null without enough data).</summary>
    public double? WeeklyCostPerPercent { get; init; }
    /// <summary>5-hour windows opened in the last 30 days, oldest first.</summary>
    public required IReadOnlyList<WindowBlock> FiveHourBlocks { get; init; }
    public bool FiveHourCalibrated { get; init; }

    /// <summary>Turns per local hour of day (24) and per weekday, Monday first (7).</summary>
    public required int[] TurnsByHour { get; init; }
    public required int[] TurnsByWeekday { get; init; }
    /// <summary>[weekday Monday-first][local hour] turn counts.</summary>
    public required int[][] TurnsByWeekdayHour { get; init; }
    public required IReadOnlyList<ContextBucket> ContextBuckets { get; init; }
    /// <summary>Cost-weighted shares of the last 30 days.</summary>
    public double OpusShare { get; init; }
    public double LargeContextShare { get; init; }
    public int ActiveDays { get; init; }
    public int IdleDays { get; init; }
    /// <summary>Most common local hour a work stretch starts, and the average stretch length.</summary>
    public int? CommonStartHour { get; init; }
    public double AvgStretchHours { get; init; }
    public int Stretches { get; init; }

    /// <summary>Projects by usage, largest first.</summary>
    public required IReadOnlyList<ProjectProfile> Projects { get; init; }

    public WeekEstimate? CurrentWeek => Weeks.LastOrDefault(w => w.IsCurrent);
    public IReadOnlyList<WeekEstimate> CompletedWeeks => Weeks.Where(w => !w.IsCurrent && w.EstimatedPercent is not null).ToList();

    /// <summary>
    /// Start of the limit week containing <paramref name="now"/>. Resets repeat every 7 days, so a reset
    /// time that has already passed (limit data from an old cache) is rolled forward.
    /// </summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now, DateTimeOffset reset) =>
        reset > now ? reset - Week * Math.Ceiling((reset - now) / Week) : reset + Week * Math.Floor((now - reset) / Week);

    public static long ContextTokens(UsageRecord r) => r.InputTokens + r.CacheReadTokens + r.CacheCreationTokens;

    public static string ProjectName(UsageRecord r) =>
        TranscriptLoader.FriendlyName(r.SessionCwd ?? TranscriptLoader.DecodeProjectFolder(r.ProjectFolder));

    public static bool IsOpus(UsageRecord r) => r.Model.Contains("opus", StringComparison.OrdinalIgnoreCase);

    public static UsageProfile Build(UsageSnapshot s, CostEstimator cost, Calibration? calibration = null)
    {
        var now = s.AsOf;
        double Cost(UsageRecord r) => cost.EstimateCost(r) ?? 0;
        var all = s.Records.OrderBy(r => r.Timestamp).ToList();
        var recent = all.Where(r => r.Timestamp >= now.AddDays(-LookbackDays)).ToList();

        var rl = s.RateLimits;
        var weeklyPct = rl?.EffectiveSevenDayPercent;
        var weeklyReset = rl?.EffectiveSevenDayResetsAt;
        var fivePct = rl?.EffectiveFiveHourPercent;
        var fiveReset = rl?.EffectiveFiveHourResetsAt;
        // The percents describe usage up to when they were fetched, which can be minutes before `now`.
        var readAt = rl is not null && rl.FetchedAt < now ? rl.FetchedAt : now;

        // Rhythm.
        var byHour = new int[24];
        var byWeekday = new int[7];
        var grid = Enumerable.Range(0, 7).Select(_ => new int[24]).ToArray();
        foreach (var r in recent)
        {
            var local = r.Timestamp.ToLocalTime();
            var wd = ((int)local.DayOfWeek + 6) % 7;
            byHour[local.Hour]++;
            byWeekday[wd]++;
            grid[wd][local.Hour]++;
        }
        var recentCost = recent.Sum(Cost);
        var activeDays = recent.Select(r => r.Timestamp.ToLocalTime().Date).Distinct().Count();
        var spanDays = recent.Count == 0 ? 0 : Math.Min(LookbackDays, (int)Math.Ceiling((now - recent[0].Timestamp).TotalDays));

        var stretchStarts = new List<DateTimeOffset>();
        var stretchHours = new List<double>();
        for (int i = 0; i < recent.Count; i++)
        {
            if (i > 0 && recent[i].Timestamp - recent[i - 1].Timestamp < StretchGap) continue;
            int j = i;
            while (j + 1 < recent.Count && recent[j + 1].Timestamp - recent[j].Timestamp < StretchGap) j++;
            stretchStarts.Add(recent[i].Timestamp);
            stretchHours.Add((recent[j].Timestamp - recent[i].Timestamp).TotalHours);
        }
        int? commonStart = stretchStarts.Count >= 3
            ? stretchStarts.GroupBy(t => t.ToLocalTime().Hour).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key
            : null;

        return new UsageProfile
        {
            AsOf = now,
            Recent = recent,
            RecentCostUsd = recentCost,
            WeeklyPercent = weeklyPct,
            WeeklyResetsAt = weeklyReset,
            FiveHourPercent = fivePct,
            FiveHourResetsAt = fiveReset,
            Weeks = BuildWeeks(all, now, readAt, weeklyPct, weeklyReset, Cost, calibration?.WeeklyDollarsPerPercent, out var weeklyPerPercent),
            WeeklyCostPerPercent = weeklyPerPercent,
            FiveHourBlocks = BuildBlocks(all, now, readAt, fivePct, fiveReset, Cost, calibration?.FiveHourDollarsPerPercent, out var calibrated),
            FiveHourCalibrated = calibrated,
            TurnsByHour = byHour,
            TurnsByWeekday = byWeekday,
            TurnsByWeekdayHour = grid,
            ContextBuckets = BuildContextBuckets(recent, Cost, recentCost),
            OpusShare = recentCost > 0 ? recent.Where(IsOpus).Sum(Cost) / recentCost : 0,
            LargeContextShare = recentCost > 0 ? recent.Where(r => ContextTokens(r) >= LargeContextTokens).Sum(Cost) / recentCost : 0,
            ActiveDays = activeDays,
            IdleDays = Math.Max(0, spanDays - activeDays),
            CommonStartHour = commonStart,
            AvgStretchHours = stretchHours.Count > 0 ? stretchHours.Average() : 0,
            Stretches = stretchStarts.Count,
            Projects = BuildProjects(recent, Cost),
        };
    }

    private static IReadOnlyList<WeekEstimate> BuildWeeks(
        List<UsageRecord> all, DateTimeOffset now, DateTimeOffset readAt, int? pct, DateTimeOffset? reset, Func<UsageRecord, double> cost,
        double? remembered, out double? perPercent)
    {
        perPercent = null;
        if (pct is null || reset is null || reset <= now || all.Count == 0) return Array.Empty<WeekEstimate>();
        var currentStart = reset.Value - Week;
        var currentCost = all.Where(r => r.Timestamp >= currentStart && r.Timestamp <= now).Sum(cost);
        var readCost = all.Where(r => r.Timestamp >= currentStart && r.Timestamp <= readAt).Sum(cost);
        perPercent = remembered ?? (pct >= MinCalibrationPercent && readCost > 0 ? readCost / pct.Value : null);

        var weeks = new List<WeekEstimate>();
        for (int i = 4; i >= 1; i--)
        {
            var start = currentStart - Week * i;
            var end = start + Week;
            if (end <= all[0].Timestamp) continue; // before Claude Code was in use
            var c = all.Where(r => r.Timestamp >= start && r.Timestamp < end).Sum(cost);
            weeks.Add(new WeekEstimate(start, end, c, perPercent is { } k ? Math.Min(100, c / k) : (double?)null, IsCurrent: false));
        }
        weeks.Add(new WeekEstimate(currentStart, now, currentCost, pct, IsCurrent: true));
        return weeks;
    }

    private static IReadOnlyList<WindowBlock> BuildBlocks(
        List<UsageRecord> all, DateTimeOffset now, DateTimeOffset readAt, int? pct, DateTimeOffset? reset, Func<UsageRecord, double> cost,
        double? remembered, out bool calibrated)
    {
        double? perPercent = remembered;
        // The real window currently open, when the limits report one.
        DateTimeOffset? openStart = pct is not null && reset is { } r5 && r5 > now ? r5 - FiveHours : null;
        if (perPercent is null && pct >= MinCalibrationPercent && openStart is { } os)
        {
            var c = all.Where(r => r.Timestamp >= os && r.Timestamp <= readAt).Sum(cost);
            if (c > 0) perPercent = c / pct!.Value;
        }
        calibrated = perPercent is not null;
        // A window can't exceed its limit, so an estimate above 100 only means the calibration is low.
        double? Estimate(double sum) => perPercent is { } k ? Math.Min(100, sum / k) : null;

        var blocks = new List<WindowBlock>();
        DateTimeOffset? start = null;
        int turns = 0;
        double sum = 0;
        foreach (var r in all.Where(r => r.Timestamp >= now.AddDays(-LookbackDays)))
        {
            if (start is null || r.Timestamp >= start.Value + FiveHours)
            {
                if (start is { } st) blocks.Add(new WindowBlock(st, turns, sum, Estimate(sum)));
                start = r.Timestamp;
                turns = 0;
                sum = 0;
            }
            turns++;
            sum += cost(r);
        }
        // The open window shows its real percent, so it agrees with the limit readout.
        if (start is { } last)
            blocks.Add(new WindowBlock(last, turns, sum, calibrated && openStart is { } open && last >= open ? pct : Estimate(sum)));
        return blocks;
    }

    private static IReadOnlyList<ProjectProfile> BuildProjects(List<UsageRecord> recent, Func<UsageRecord, double> cost)
    {
        var total = Math.Max(1e-9, recent.Sum(cost));
        return recent
            .GroupBy(ProjectName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var c = g.Sum(cost);
                return new ProjectProfile(
                    Name: g.Key,
                    Sessions: g.Select(r => r.SessionId).Distinct().Count(),
                    Turns: g.Count(),
                    CostUsd: c,
                    Share: c / total,
                    OpusShare: c > 0 ? g.Where(IsOpus).Sum(cost) / c : 0,
                    AvgContextTokens: (long)g.Average(ContextTokens),
                    PeakContextTokens: g.Max(ContextTokens))
                {
                    SonnetShare = c > 0 ? g.Where(r => r.Model.Contains("sonnet", StringComparison.OrdinalIgnoreCase)).Sum(cost) / c : 0,
                };
            })
            .OrderByDescending(p => p.CostUsd)
            .ToList();
    }

    private static IReadOnlyList<ContextBucket> BuildContextBuckets(List<UsageRecord> recent, Func<UsageRecord, double> cost, double total) =>
        Buckets.Select(b =>
        {
            var inBucket = recent.Where(r => ContextTokens(r) >= b.Min && ContextTokens(r) < b.Max).ToList();
            var c = inBucket.Sum(cost);
            return new ContextBucket(b.Label, b.Min, b.Max, inBucket.Count, c, total > 0 ? c / total : 0);
        }).ToList();
}
