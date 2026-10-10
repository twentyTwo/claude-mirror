using System.Globalization;

namespace ClaudeMirror.Core;

public enum HeadroomStatus { OnTrack = 0, Room = 1, Overpacing = 2, Exhausted = 3 }

/// <summary>Where the current week stands: what's left, how fast it's going, and what a typical day of yours costs.</summary>
public sealed record WeeklyHeadroom(
    double UsedPercent, double ElapsedFraction, DateTimeOffset ResetsAt, TimeSpan Left,
    double? ProjectedPercent, double? TypicalDayPercent, double PerDayToFill, HeadroomStatus Status,
    string Headline, string Guidance);

/// <summary>Average usage on one weekday; AvgPercent is a share of the weekly limit when calibrated.</summary>
public sealed record WeekdayUsage(string Label, double AvgCostUsd, double? AvgPercent, double Share);

/// <summary>Usage per weekday, Monday first, with the heaviest and lightest day.</summary>
public sealed record WeekdayPattern(IReadOnlyList<WeekdayUsage> Days, int Heaviest, int Lightest, string Headline, string Guidance);

/// <summary>The longest daily stretch of hours with (almost) no Claude Code activity.</summary>
public sealed record QuietHours(int StartHour, int Hours, double WindowsPerActiveDay, string Headline, string Guidance);

/// <summary>Median and upper-quartile context size at a given turn number across sessions.</summary>
public sealed record ContextPoint(int Turn, long Median, long Upper);

/// <summary>When to start a fresh context, what staying too long costs, and how to hand off.</summary>
public sealed record ContextGuide(
    long FreshAtTokens, int? MedianTurnsToFresh, double? CostMultiplier, int SessionsPastFresh,
    int TurnsPastFresh, double ShareOfUsagePastFresh, IReadOnlyList<ContextPoint> Growth,
    IReadOnlyList<string> Techniques, string Headline, string Guidance);

public sealed record CoachReport(WeeklyHeadroom? Headroom, WeekdayPattern? Weekdays, QuietHours? Quiet, ContextGuide? Context);

/// <summary>
/// Companion view of the usage profile: turns numbers into "how much room is left, when to
/// work, when to schedule, when to start fresh". Percentages of the weekly limit come from
/// the profile's calibration; without live limit data the figures fall back to usage shares.
/// </summary>
public static class CoachEngine
{
    /// <summary>Context size at which a fresh session usually pays off (well before the 150K "heavy" line).</summary>
    public const long FreshContextTokens = 100_000;
    /// <summary>An hour with at most this share of turns counts as quiet.</summary>
    private const double QuietHourShare = 0.01;
    private static readonly string[] Weekdays = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    public static readonly IReadOnlyList<string> FreshContextTechniques =
    [
        "Hand off, then clear: ask \"Write the current state, decisions and next steps to HANDOFF.md\", run /clear, then start with \"Read HANDOFF.md and continue\".",
        "Mid-task and want to keep going? /compact with a focus, e.g. \"/compact keep the API decisions and the failing tests\" — Claude keeps what you name and drops the rest.",
        "Keep the plan in the repo (PLAN.md or a checklist) so a fresh session is up to speed after one read.",
        "Send searches to a subagent (\"use a subagent to find where X is handled\") — only its summary lands in your context.",
        "Rewind instead of piling on corrections: Esc Esc jumps back to an earlier message and drops everything after it.",
        "/context shows what fills the window: disable MCP servers you don't use and keep CLAUDE.md short.",
        "--continue / --resume reload the whole old context; start a new session for a new task.",
    ];

    public static CoachReport Build(UsageProfile p, CostEstimator estimator)
    {
        double Cost(UsageRecord r) => estimator.EstimateCost(r) ?? 0;
        return new(Headroom(p, Cost), WeekdayRhythm(p, Cost), Quiet(p), Context(p, Cost));
    }

    // ── Weekly headroom ──────────────────────────────────────────────────────

    public static WeeklyHeadroom? Headroom(UsageProfile p, Func<UsageRecord, double> cost)
    {
        if (p.WeeklyPercent is not int pct || p.WeeklyResetsAt is not { } reset || reset <= p.AsOf) return null;
        var left = reset - p.AsOf;
        var elapsed = Math.Clamp(1 - left / UsageProfile.Week, 0, 1);
        var used = (double)pct;
        double? projected = elapsed >= 0.1 ? used / elapsed : null;
        var daysLeft = Math.Max(left.TotalDays, 1.0 / 24);
        var perDay = Math.Max(0, 100 - used) / Math.Max(daysLeft, 1);

        double? typical = null;
        if (p.WeeklyCostPerPercent is { } k && k > 0)
        {
            var dayCosts = p.Recent.GroupBy(r => r.Timestamp.ToLocalTime().Date).Select(g => g.Sum(r => cost(r))).ToList();
            if (dayCosts.Count > 0) typical = dayCosts.Average() / k; // mean: a few heavy days are what drains the week
        }

        var resetText = $"resets {When(reset)} (in {Span(left)})";
        if (used >= 100)
            return new(used, elapsed, reset, left, projected, typical, 0, HeadroomStatus.Exhausted,
                "This week's limit is used up",
                $"The week {resetText}. Use the time to write specs and task lists, so the next week starts with ready-to-run work.");

        if (projected is { } pr && pr > 105)
        {
            var target = Math.Max(0, 100 - used) / Math.Max(daysLeft, 1);
            var typicalNote = typical is { } t && t > target * 1.15 ? $" (a typical day of yours uses ~{t:0}%)" : "";
            return new(used, elapsed, reset, left, projected, typical, perDay, HeadroomStatus.Overpacing,
                $"On pace for ~{pr:0}% — you'll run out early",
                $"{100 - used:0}% left, {resetText}. Keep to ~{target:0}% a day{typicalNote}: Sonnet for routine edits, Opus for the hard parts.");
        }

        if (projected is null or < 80)
        {
            var free = 100 - used;
            string guidance;
            if (left < TimeSpan.FromDays(1))
            {
                guidance = $"It expires when the week {resetText}. Queue backlog work now — tests, refactors, docs, a code review — or run a second session in parallel.";
            }
            else
            {
                var days = typical is { } t && t > 0.5 ? free / t : (double?)null;
                var room = days switch
                {
                    >= 3 => $" That's ~{days:0} typical days of your usage — enough to run a second session alongside your normal work.",
                    >= 1 => $" That's ~{days:0.#} typical day{(days >= 1.5 ? "s" : "")} of your usage.",
                    _ => "",
                };
                guidance = $"You can use ~{perDay:0}% a day until the week {resetText}.{room} Whatever is left at the reset is lost.";
            }
            return new(used, elapsed, reset, left, projected, typical, perDay, HeadroomStatus.Room,
                $"{free:0}% of this week is still free", guidance);
        }

        return new(used, elapsed, reset, left, projected, typical, perDay, HeadroomStatus.OnTrack,
            $"On track: {used:0}% used, heading for ~{projected:0}%",
            $"You're using your plan well. ~{perDay:0}% a day keeps you on course until the week {resetText}.");
    }

    // ── Weekday rhythm ───────────────────────────────────────────────────────

    public static WeekdayPattern? WeekdayRhythm(UsageProfile p, Func<UsageRecord, double> cost)
    {
        var from = p.AsOf.AddDays(-UsageProfile.LookbackDays);
        var records = p.Recent.Where(r => r.Timestamp >= from).ToList();
        if (records.Count == 0) return null;
        var firstDay = records[0].Timestamp.ToLocalTime().Date;
        var today = p.AsOf.ToLocalTime().Date;
        if ((today - firstDay).TotalDays < 6) return null; // less than a week of history

        // How often each weekday occurred in the observed span, so averages aren't skewed by a partial first week.
        var occurrences = new int[7];
        for (var d = firstDay; d <= today; d = d.AddDays(1)) occurrences[Index(d.DayOfWeek)]++;

        var costs = new double[7];
        foreach (var r in records) costs[Index(r.Timestamp.ToLocalTime().DayOfWeek)] += cost(r);
        var total = costs.Sum();
        if (total <= 0) return null;

        // Shares compare average days, so a weekday that occurred five times in the span doesn't outweigh one that occurred four.
        var averages = Enumerable.Range(0, 7).Select(i => occurrences[i] > 0 ? costs[i] / occurrences[i] : 0).ToArray();
        var k = p.WeeklyCostPerPercent;
        var days = Enumerable.Range(0, 7)
            .Select(i => new WeekdayUsage(Weekdays[i], averages[i], k is { } kk && kk > 0 ? averages[i] / kk : null, averages[i] / averages.Sum()))
            .ToList();

        var heaviest = Enumerable.Range(0, 7).MaxBy(i => days[i].AvgCostUsd);
        var lightest = Enumerable.Range(0, 7).MinBy(i => days[i].AvgCostUsd);
        string Amount(WeekdayUsage d) => d.AvgPercent is { } pc ? $"~{pc:0}% of the weekly limit" : $"{d.Share:P0} of your usage";

        var idle = Enumerable.Range(0, 7).Where(i => days[i].Share < 0.02).Select(i => FullName(i)).ToList();
        var headline = $"{FullName(heaviest)} is your busiest day; {FullName(lightest)} the quietest";

        var tight = p.CompletedWeeks.Any(w => w.EstimatedPercent >= 90) || Projected(p) > 100;
        var parts = new List<string> { $"An average {FullName(heaviest)} uses {Amount(days[heaviest])}, a {FullName(lightest)} {Amount(days[lightest])}." };
        if (tight)
        {
            parts.Add($"Your week is tight, so spread the load: move backlog work off {FullName(heaviest)} to {FullName(lightest)} instead of adding more.");
        }
        else
        {
            parts.Add(idle.Count > 0
                ? $"{Join(idle)} {(idle.Count == 1 ? "is" : "are")} nearly unused — capacity you've already paid for. Queue a long task before you sign off (tests, refactors, docs) so Claude works while you don't."
                : $"Use quieter days like {FullName(lightest)} for bigger, well-specified tasks you can hand off and review later.");
        }
        if (p.WeeklyResetsAt is { } reset)
        {
            var before = FullName(Index(reset.ToLocalTime().AddDays(-1).DayOfWeek));
            parts.Add($"Your week resets on {reset.ToLocalTime().ToString("dddd HH:mm", CultureInfo.InvariantCulture)} — check the meter on {before}; anything left then is use-it-or-lose-it.");
        }

        return new WeekdayPattern(days, heaviest, lightest, headline, string.Join(" ", parts));
    }

    // ── Quiet hours ──────────────────────────────────────────────────────────

    public static QuietHours? Quiet(UsageProfile p)
    {
        var turns = p.TurnsByHour;
        var total = turns.Sum();
        if (total < 50) return null;

        // Longest circular run of quiet hours (wraps past midnight).
        var quiet = turns.Select(t => t <= total * QuietHourShare).ToArray();
        if (quiet.All(q => q)) return null;
        int bestStart = 0, bestLen = 0;
        for (int start = 0; start < 24; start++)
        {
            if (!quiet[start] || quiet[(start + 23) % 24]) continue; // only start at the beginning of a run
            int len = 0;
            while (len < 24 && quiet[(start + len) % 24]) len++;
            if (len > bestLen) (bestStart, bestLen) = (start, len);
        }
        if (bestLen < 5) return null; // not even one full 5-hour window

        var activeDays = p.FiveHourBlocks.Select(b => b.Start.ToLocalTime().Date).Distinct().Count();
        var perDay = activeDays > 0 ? (double)p.FiveHourBlocks.Count / activeDays : 0;
        var end = (bestStart + bestLen) % 24;
        var windows = bestLen / 5;
        var headline = windows >= 2
            ? $"{Hour(bestStart)}–{Hour(end)} is idle: {windows} free 5-hour windows a day"
            : $"{Hour(bestStart)}–{Hour(end)} is idle: a free 5-hour window every day";

        var tight = p.CompletedWeeks.Any(w => w.EstimatedPercent >= 90) || Projected(p) > 100;
        var opened = perDay > 0 ? $"On active days you open ~{perDay:0.#} of the ~4 five-hour windows a day can hold. " : "";
        var guidance = tight
            ? opened + "Your weekly limit is the bottleneck, so night work only shifts usage — use these hours for long jobs that would otherwise tie up your daytime windows."
            : opened + $"The 5-hour limit resets on its own, so work started here doesn't eat into your daytime windows. Before you stop, kick off a long, well-specified task in its own git worktree, or schedule a headless run (claude -p \"…\") with Task Scheduler around {Hour(bestStart + 1)}.";

        return new QuietHours(bestStart, bestLen, perDay, headline, guidance);
    }

    // ── Fresh context ────────────────────────────────────────────────────────

    public static ContextGuide? Context(UsageProfile p, Func<UsageRecord, double> cost)
    {
        var sessions = p.Recent.GroupBy(r => r.SessionId).Select(g => g.ToList()).Where(s => s.Count >= 2).ToList();
        if (sessions.Count == 0) return null;

        var crossings = sessions
            .Select(s => s.FindIndex(r => UsageProfile.ContextTokens(r) >= FreshContextTokens))
            .Where(i => i >= 0).Select(i => (double)(i + 1)).ToList();
        int? turnsToFresh = crossings.Count >= 2 ? (int)Math.Round(Median(crossings)) : null;

        var past = p.Recent.Where(r => UsageProfile.ContextTokens(r) >= FreshContextTokens).ToList();
        var small = p.Recent.Where(r => UsageProfile.ContextTokens(r) < 50_000).ToList();
        double? multiplier = past.Count >= 5 && small.Count >= 5 && small.Average(r => cost(r)) > 0
            ? past.Average(r => cost(r)) / small.Average(r => cost(r))
            : null;
        var share = p.RecentCostUsd > 0 ? past.Sum(r => cost(r)) / p.RecentCostUsd : 0;
        var sessionsPast = sessions.Count(s => s.Any(r => UsageProfile.ContextTokens(r) >= FreshContextTokens));

        var headline = turnsToFresh is { } n
            ? $"Start fresh around {Formatting.CompactTokens(FreshContextTokens)} context — about every {n} turns for you"
            : $"Start fresh around {Formatting.CompactTokens(FreshContextTokens)} context";
        var parts = new List<string>();
        if (multiplier is { } m && m >= 1.2)
            parts.Add($"Every turn re-reads the whole conversation: a turn past {Formatting.CompactTokens(FreshContextTokens)} costs ~{m:0.#}× one under 50K.");
        else
            parts.Add("Every turn re-reads the whole conversation, so each message in a long session costs more than the last.");
        if (sessionsPast > 0)
            parts.Add($"{sessionsPast} of {sessions.Count} sessions went past it, and those turns were {share:P0} of your usage.");
        parts.Add("Run /context to see where you are; hand off and /clear once a task is done or the context passes the line.");

        return new ContextGuide(FreshContextTokens, turnsToFresh, multiplier, sessionsPast, past.Count, share,
            Growth(sessions), FreshContextTechniques, headline, string.Join(" ", parts));
    }

    /// <summary>Median and 75th-percentile context per turn number, while at least 3 sessions are still running.</summary>
    private static IReadOnlyList<ContextPoint> Growth(List<List<UsageRecord>> sessions)
    {
        var longest = sessions.Select(s => s.Count).OrderDescending().Skip(2).FirstOrDefault();
        if (longest < 2) return Array.Empty<ContextPoint>();
        var step = Math.Max(1, (int)Math.Ceiling(longest / 24.0 / 5) * 5);
        var turns = new List<int> { 1 };
        for (int t = step; t <= longest; t += step) if (t > 1) turns.Add(t);

        return turns.Select(t =>
        {
            var values = sessions.Where(s => s.Count >= t).Select(s => (double)UsageProfile.ContextTokens(s[t - 1])).ToList();
            return new ContextPoint(t, (long)Median(values), (long)Percentile(values, 0.75));
        }).ToList();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static double? Projected(UsageProfile p)
    {
        if (p.CurrentWeek is not { EstimatedPercent: { } cur } week) return null;
        var elapsed = (p.AsOf - week.Start) / UsageProfile.Week;
        return elapsed >= 0.1 ? cur / elapsed : null;
    }

    private static int Index(DayOfWeek d) => ((int)d + 6) % 7;

    private static string FullName(int mondayIndex) => ((DayOfWeek)((mondayIndex + 1) % 7)).ToString();

    private static string Join(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Concat(items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static double Median(IReadOnlyList<double> values) => Percentile(values, 0.5);

    private static double Percentile(IReadOnlyList<double> values, double f)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToList();
        var pos = f * (sorted.Count - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(lo + 1, sorted.Count - 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static string Hour(int h) => $"{((h % 24) + 24) % 24:00}:00";

    private static string When(DateTimeOffset t) => t.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);

    private static string Span(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
        : $"{Math.Max(0, (int)t.TotalMinutes)}m";
}
