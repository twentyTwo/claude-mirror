using System.Globalization;

namespace ClaudeMirror.Core;

/// <summary>One billable assistant response extracted from a transcript line.</summary>
public sealed record UsageRecord(
    DateTimeOffset Timestamp,
    string SessionId,
    string Uuid,
    string? SessionCwd,
    string ProjectFolder,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheCreationTokens,
    long CacheReadTokens,
    string? GitBranch = null,
    int ToolCalls = 0,
    string? ResponseId = null)
{
    public long TotalTokens => InputTokens + OutputTokens + CacheCreationTokens + CacheReadTokens;
}

/// <summary>Aggregated token counters. Totals include cache traffic.</summary>
public sealed record UsageTotals(long Input, long Output, long CacheCreation, long CacheRead)
{
    public long Total => Input + Output + CacheCreation + CacheRead;
    public static UsageTotals operator +(UsageTotals a, UsageTotals b) =>
        new(a.Input + b.Input, a.Output + b.Output, a.CacheCreation + b.CacheCreation, a.CacheRead + b.CacheRead);
    public static readonly UsageTotals Zero = new(0, 0, 0, 0);
}

public sealed record DailyUsage(DateTime Date, UsageTotals Totals, double EstimatedCostUsd, bool HasUnknownCost);

public sealed record ProjectUsage(
    string DisplayName,
    string FullPath,
    UsageTotals Totals,
    double EstimatedCostUsd,
    bool HasUnknownCost,
    int Sessions,
    DateTimeOffset LastUsed);

public sealed record ModelUsage(string Model, UsageTotals Totals, double EstimatedCostUsd, bool HasUnknownCost);

public sealed record SessionSummary(
    string SessionId,
    string ProjectDisplayName,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    int Messages,
    UsageTotals Totals,
    double EstimatedCostUsd,
    bool HasUnknownCost)
{
    /// <summary>Claude Code's generated (or user-set) session title, when the transcript has one.</summary>
    public string? Title { get; init; }
    public string ProjectFullPath { get; init; } = "";
    public string? GitBranch { get; init; }
    /// <summary>Model that produced the most turns in the session.</summary>
    public string PrimaryModel { get; init; } = "";
    public int ToolCalls { get; init; }
    /// <summary>Largest context (input + cache) seen on a single turn.</summary>
    public long PeakContextTokens { get; init; }
    public TimeSpan Duration => EndedAt - StartedAt;
}

/// <summary>Token usage inside a rolling window ending at "now" (5-hour or 7-day).</summary>
public sealed record WindowUsage(string Label, DateTimeOffset WindowStart, UsageTotals Totals, double EstimatedCostUsd, bool HasUnknownCost);

public sealed record UsageSnapshot(
    DateTimeOffset AsOf,
    IReadOnlyList<UsageRecord> Records,
    IReadOnlyList<DailyUsage> Daily,
    IReadOnlyList<ProjectUsage> Projects,
    IReadOnlyList<ModelUsage> Models,
    IReadOnlyList<SessionSummary> Sessions,
    WindowUsage FiveHourWindow,
    WindowUsage SevenDayWindow,
    UsageTotals GrandTotal,
    double TotalEstimatedCostUsd,
    bool HasUnknownCost,
    string? UserRateLimitTier,
    string? OrganizationRateLimitTier,
    RateLimitInfo? RateLimits);

public enum UsagePressureState { Unknown = 0, Ok = 1, Warning = 2, High = 3 }

/// <summary>Fraction of budget consumed per window (null = no budget configured) plus the worst-case state.</summary>
public sealed record UsagePressure(double? FiveHourFraction, double? WeeklyFraction, UsagePressureState State)
{
    public const double WarningThreshold = 0.70;
    public const double HighThreshold = 0.90;

    /// <summary>When the 5-hour window resets. Null with token budgets, or when no window is running (one starts with the next message).</summary>
    public DateTimeOffset? FiveHourResetsAt { get; init; }

    /// <summary>When the weekly limit resets. Null with token budgets.</summary>
    public DateTimeOffset? WeeklyResetsAt { get; init; }

    public static UsagePressure Evaluate(WindowUsage fiveHour, WindowUsage sevenDay, long fiveHourBudget, long weeklyBudget)
    {
        double? five = fiveHourBudget > 0 ? Math.Min(1.0, (double)fiveHour.Totals.Total / fiveHourBudget) : null;
        double? week = weeklyBudget > 0 ? Math.Min(1.0, (double)sevenDay.Totals.Total / weeklyBudget) : null;
        return FromFractions(five, week, severity: null);
    }

    /// <summary>Pressure from Claude Code's real cached rate limits (percent + severity).</summary>
    public static UsagePressure FromRateLimits(RateLimitInfo info)
    {
        double? five = info.EffectiveFiveHourPercent is { } f ? Math.Min(1.0, f / 100.0) : null;
        double? week = info.EffectiveSevenDayPercent is { } w ? Math.Min(1.0, w / 100.0) : null;
        return FromFractions(five, week, info.DrivingLimit?.Severity) with
        {
            FiveHourResetsAt = five is null ? null : info.EffectiveFiveHourResetsAt,
            WeeklyResetsAt = week is null ? null : info.EffectiveSevenDayResetsAt,
        };
    }

    /// <summary>
    /// This pressure at <paramref name="now"/>: a window whose reset has passed since the
    /// data was read is back to 0% (the weekly one rolls to its next reset), as
    /// <see cref="RateLimitInfo.AsOf"/> does on the next refresh. Lets a display that ticks
    /// between refreshes count down past a reset instead of sitting at "&lt;1m".
    /// </summary>
    public UsagePressure AsOf(DateTimeOffset now)
    {
        var fiveRolled = FiveHourResetsAt is { } f && f <= now;
        var weekRolled = WeeklyResetsAt is { } w && w <= now;
        if (!fiveRolled && !weekRolled) return this;

        var five = fiveRolled ? 0 : FiveHourFraction;
        var week = weekRolled ? 0 : WeeklyFraction;
        return FromFractions(five, week, severity: null) with
        {
            FiveHourResetsAt = fiveRolled ? null : FiveHourResetsAt,
            WeeklyResetsAt = weekRolled ? RateLimitInfo.NextWeekly(WeeklyResetsAt!.Value, now) : WeeklyResetsAt,
        };
    }

    private static UsagePressure FromFractions(double? five, double? week, string? severity)
    {
        var state = UsagePressureState.Unknown;
        foreach (var f in new[] { five, week })
        {
            if (f is not double fv) continue;
            var s = SeverityState(severity, fv);
            if (s > state) state = s;
        }
        return new UsagePressure(five, week, state);
    }

    private static UsagePressureState SeverityState(string? severity, double fraction) => severity switch
    {
        "critical" or "locked" => UsagePressureState.High,
        "warning" => UsagePressureState.Warning,
        _ => fraction >= HighThreshold ? UsagePressureState.High
            : fraction >= WarningThreshold ? UsagePressureState.Warning
            : UsagePressureState.Ok,
    };
}

public static class Formatting
{
    public static string CompactTokens(long tokens) => tokens switch
    {
        >= 1_000_000_000 => (tokens / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "B",
        >= 1_000_000 => (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => tokens.ToString(CultureInfo.InvariantCulture),
    };

    public static string CompactUsd(double usd) => usd switch
    {
        >= 1000 => "$" + usd.ToString("N0", CultureInfo.InvariantCulture),
        >= 10 => "$" + usd.ToString("N1", CultureInfo.InvariantCulture),
        >= 1 => "$" + usd.ToString("N2", CultureInfo.InvariantCulture),
        _ => "$" + usd.ToString("N3", CultureInfo.InvariantCulture),
    };

    /// <summary>Time until a limit resets, compact: "&lt;1m", "45m", "2h 05m", "3d 4h".</summary>
    public static string TimeLeft(TimeSpan left) =>
        left < TimeSpan.FromMinutes(1) ? "<1m"
        : left < TimeSpan.FromHours(1) ? $"{(int)left.TotalMinutes}m"
        : left < TimeSpan.FromDays(1) ? $"{(int)left.TotalHours}h {left.Minutes:D2}m"
        : $"{(int)left.TotalDays}d {left.Hours}h";

    /// <summary>Time left until <paramref name="resetsAt"/>; null when the reset time is unknown.</summary>
    public static string? TimeLeft(DateTimeOffset? resetsAt, DateTimeOffset now) =>
        resetsAt is { } r ? TimeLeft(r - now) : null;

    /// <summary>Local reset clock time: "09:30" today, otherwise with the weekday ("Fri 18:00").</summary>
    public static string ResetClock(DateTimeOffset resetsAt, DateTimeOffset now)
    {
        var local = resetsAt.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
    }
}
