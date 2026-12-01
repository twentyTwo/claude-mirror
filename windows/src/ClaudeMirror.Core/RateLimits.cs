using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>One rate-limit window as reported by Claude Code's usage cache (percent + reset time).</summary>
public sealed record RateLimitWindow(
    int? UtilizationPercent,
    DateTimeOffset? ResetsAt,
    double? LimitDollars,
    double? UsedDollars,
    double? RemainingDollars,
    string? LockedReason);

/// <summary>Single entry of the "limits" array: kind (session / weekly_all / …), percent, severity.</summary>
public sealed record RateLimitEntry(string Kind, string Group, int Percent, string Severity, DateTimeOffset? ResetsAt, bool IsActive);

/// <summary>
/// Real rate-limit state mirrored from Claude Code's `cachedUsageUtilization` in
/// ~/.claude.json. Claude Code fetches this from Anthropic's API and refreshes
/// the cache as it runs; the fetch timestamp tells how current it is.
/// </summary>
public sealed record RateLimitInfo(
    DateTimeOffset FetchedAt,
    RateLimitWindow? FiveHour,
    RateLimitWindow? SevenDay,
    IReadOnlyList<RateLimitEntry> Limits)
{
    /// <summary>The limit currently driving Claude Code's own warnings: the active entry, else the higher percent.</summary>
    public RateLimitEntry? DrivingLimit =>
        Limits.FirstOrDefault(l => l.IsActive)
        ?? Limits.OrderByDescending(l => l.Percent).FirstOrDefault();

    public int DrivingPercent => DrivingLimit?.Percent ?? Math.Max(FiveHour?.UtilizationPercent ?? 0, SevenDay?.UtilizationPercent ?? 0);

    private RateLimitEntry? SessionEntry => Limits.FirstOrDefault(l => l.Kind is "session" or "five_hour");

    /// <summary>The all-models weekly entry; a model-specific weekly entry (same group) only when that is all there is.</summary>
    private RateLimitEntry? WeeklyEntry =>
        Limits.FirstOrDefault(l => l.Kind == "weekly_all") ?? Limits.FirstOrDefault(l => l.Group == "weekly");

    /// <summary>5-hour percent: flat window when present, else the session entry of limits[]. The live API writes floats and can null the flat windows.</summary>
    public int? EffectiveFiveHourPercent => FiveHour?.UtilizationPercent ?? SessionEntry?.Percent;

    /// <summary>Weekly percent: flat window when present, else the weekly entry of limits[].</summary>
    public int? EffectiveSevenDayPercent => SevenDay?.UtilizationPercent ?? WeeklyEntry?.Percent;

    public DateTimeOffset? EffectiveFiveHourResetsAt => FiveHour?.ResetsAt ?? SessionEntry?.ResetsAt;

    public DateTimeOffset? EffectiveSevenDayResetsAt => SevenDay?.ResetsAt ?? WeeklyEntry?.ResetsAt;

    /// <summary>
    /// The state as of <paramref name="now"/>: a window whose reset time has passed
    /// has rolled over to 0%. Claude Code's cache can be days old, and without this
    /// it shows a long-gone window's percent. The weekly window keeps its cadence,
    /// so its next reset is known; a new 5-hour window only starts on the next
    /// message, so its reset is unknown until the next fetch.
    /// </summary>
    public RateLimitInfo AsOf(DateTimeOffset now)
    {
        RateLimitWindow? Roll(RateLimitWindow? w, bool weekly) =>
            w?.ResetsAt is { } r && r <= now
                ? w with { UtilizationPercent = 0, ResetsAt = weekly ? NextWeekly(r, now) : null, UsedDollars = null, RemainingDollars = null }
                : w;

        return this with
        {
            FiveHour = Roll(FiveHour, weekly: false),
            SevenDay = Roll(SevenDay, weekly: true),
            Limits = Limits.Select(l => l.ResetsAt is { } r && r <= now
                    ? l with { Percent = 0, Severity = "normal", ResetsAt = l.Group == "weekly" ? NextWeekly(r, now) : null }
                    : l)
                .ToList(),
        };
    }

    internal static DateTimeOffset NextWeekly(DateTimeOffset passed, DateTimeOffset now) =>
        passed.AddDays(7 * (Math.Floor((now - passed).TotalDays / 7) + 1));
}

public static class RateLimitReader
{
    /// <summary>Reads cachedUsageUtilization from ~/.claude.json. Null when absent or unreadable.</summary>
    public static RateLimitInfo? Read(string homeDirectory)
    {
        var path = Path.Combine(homeDirectory, ".claude.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("cachedUsageUtilization", out var cached)) return null;

            var fetchedAt = cached.TryGetProperty("fetchedAtMs", out var msEl) && msEl.TryGetInt64(out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : (DateTimeOffset?)null;
            if (fetchedAt is null) return null;

            if (!cached.TryGetProperty("utilization", out var util)) return null;
            return ParseUtilization(util, fetchedAt.Value);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a utilization object — the payload of api.anthropic.com/api/oauth/usage,
    /// and the same shape nested under cachedUsageUtilization.utilization.
    /// </summary>
    public static RateLimitInfo? ParseUtilization(JsonElement utilization, DateTimeOffset fetchedAt)
    {
        if (utilization.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return new RateLimitInfo(
                FetchedAt: fetchedAt,
                FiveHour: ReadWindow(utilization, "five_hour"),
                SevenDay: ReadWindow(utilization, "seven_day"),
                Limits: ReadLimits(utilization));
        }
        catch
        {
            return null;
        }
    }

    private static RateLimitWindow? ReadWindow(JsonElement util, string name)
    {
        if (!util.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        return new RateLimitWindow(
            UtilizationPercent: ReadInt(w, "utilization"),
            ResetsAt: ReadDate(w, "resets_at"),
            LimitDollars: ReadDouble(w, "limit_dollars"),
            UsedDollars: ReadDouble(w, "used_dollars"),
            RemainingDollars: ReadDouble(w, "remaining_dollars"),
            LockedReason: ReadString(w, "locked_reason"));
    }

    private static IReadOnlyList<RateLimitEntry> ReadLimits(JsonElement util)
    {
        if (!util.TryGetProperty("limits", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<RateLimitEntry>();

        var list = new List<RateLimitEntry>();
        foreach (var e in arr.EnumerateArray())
        {
            var percent = ReadInt(e, "percent") ?? 0;
            list.Add(new RateLimitEntry(
                Kind: ReadString(e, "kind") ?? "",
                Group: ReadString(e, "group") ?? "",
                Percent: percent,
                Severity: ReadString(e, "severity") ?? "normal",
                ResetsAt: ReadDate(e, "resets_at"),
                IsActive: e.TryGetProperty("is_active", out var a) && a.ValueKind == JsonValueKind.True));
        }
        return list;
    }

    private static string? ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? ReadInt(JsonElement parent, string name)
    {
        // The live API writes utilization as a float (12.0) while the local
        // cache stores an int (12); accept both.
        if (!parent.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return null;
        if (el.TryGetInt32(out var i)) return i;
        if (el.TryGetDouble(out var d)) return (int)Math.Round(d);
        return null;
    }

    private static double? ReadDouble(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : null;

    private static DateTimeOffset? ReadDate(JsonElement parent, string name)
    {
        if (parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(el.GetString(), out var dt))
            return dt;
        return null;
    }
}
