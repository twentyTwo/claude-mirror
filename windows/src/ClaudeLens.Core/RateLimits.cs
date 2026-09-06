using System.Text.Json;

namespace ClaudeLens.Core;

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

            return new RateLimitInfo(
                FetchedAt: fetchedAt.Value,
                FiveHour: ReadWindow(util, "five_hour"),
                SevenDay: ReadWindow(util, "seven_day"),
                Limits: ReadLimits(util));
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

    private static int? ReadInt(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) || el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out v)) ? v : null;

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
