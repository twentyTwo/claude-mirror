using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeMirror.Core;

/// <summary>One real limit reading paired with the API-price cost spent in that window up to the reading.</summary>
public sealed record CalibrationSample(string Kind, DateTimeOffset WindowStart, int Percent, double CostUsd, DateTimeOffset ObservedAt)
{
    [JsonIgnore] public double DollarsPerPercent => CostUsd / Percent;
}

/// <summary>API-price dollars per percent of each limit; null where no usable reading exists yet.</summary>
public sealed record Calibration(double? WeeklyDollarsPerPercent, double? FiveHourDollarsPerPercent);

/// <summary>
/// Remembers real limit readings so estimates don't swing with whatever the current window happens
/// to show (a window at 3% scales everything ±17%; right after a reset there is nothing to scale from).
/// Each window keeps its highest-percent reading. The calibration is the highest dollars-per-percent
/// among recent readings: claude.ai chats and Cowork count toward the same limits but aren't in the
/// transcripts, so they can only push a reading's dollars-per-percent down — the highest one is the
/// least contaminated.
/// </summary>
public sealed class CalibrationStore
{
    public const string Weekly = "weekly";
    public const string FiveHour = "five_hour";
    /// <summary>Readings below this are too coarse (integer percents) to keep.</summary>
    public const int MinPercent = 5;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan SameWindow = TimeSpan.FromMinutes(2);

    private readonly string? _path;
    private readonly List<CalibrationSample> _samples;

    public IReadOnlyList<CalibrationSample> Samples => _samples;

    /// <param name="path">File to persist to; null keeps the samples in memory only.</param>
    public CalibrationStore(string? path = null)
    {
        _path = path;
        _samples = Load(path);
    }

    public static string DefaultPath => Path.Combine(AppSettings.DefaultDirectory, "calibration.json");

    /// <summary>Records the readings in <paramref name="limits"/> against the cost spent up to when they were fetched.</summary>
    public void Observe(RateLimitInfo? limits, IReadOnlyList<UsageRecord> records, Func<UsageRecord, double> cost)
    {
        if (limits is null) return;
        var changed = Observe(Weekly, limits.EffectiveSevenDayPercent, limits.EffectiveSevenDayResetsAt, UsageProfile.Week, limits.FetchedAt, records, cost);
        changed |= Observe(FiveHour, limits.EffectiveFiveHourPercent, limits.EffectiveFiveHourResetsAt, UsageProfile.FiveHours, limits.FetchedAt, records, cost);
        changed |= _samples.RemoveAll(s => limits.FetchedAt - s.ObservedAt > MaxAge + TimeSpan.FromDays(5)) > 0;
        if (changed) Save();
    }

    private bool Observe(string kind, int? percent, DateTimeOffset? reset, TimeSpan length, DateTimeOffset at,
        IReadOnlyList<UsageRecord> records, Func<UsageRecord, double> cost)
    {
        if (percent is not int pct || pct < MinPercent || reset is not { } r || at >= r) return false;
        var start = r - length;
        var spent = records.Where(x => x.Timestamp >= start && x.Timestamp <= at).Sum(cost);
        if (spent <= 0) return false;

        var i = _samples.FindIndex(s => s.Kind == kind && (s.WindowStart - start).Duration() < SameWindow);
        if (i >= 0)
        {
            // Within a window keep the highest percent; at the same percent the lowest cost (closest to the tick).
            var old = _samples[i];
            if (pct < old.Percent || (pct == old.Percent && spent >= old.CostUsd)) return false;
            _samples.RemoveAt(i);
        }
        _samples.Add(new CalibrationSample(kind, start, pct, spent, at));
        return true;
    }

    public Calibration Best(DateTimeOffset now) => new(Best(Weekly, now), Best(FiveHour, now));

    private double? Best(string kind, DateTimeOffset now)
    {
        var recent = _samples.Where(s => s.Kind == kind && now - s.ObservedAt <= MaxAge).ToList();
        return recent.Count > 0 ? recent.Max(s => s.DollarsPerPercent) : null;
    }

    private static List<CalibrationSample> Load(string? path)
    {
        if (path is null || !File.Exists(path)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<CalibrationSample>>(File.ReadAllText(path)) ?? [])
                .Where(s => s.Percent >= MinPercent && s.CostUsd > 0).ToList();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_samples, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
