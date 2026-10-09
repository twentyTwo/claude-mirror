using System.Text.RegularExpressions;

namespace ClaudeMirror.Core;

/// <summary>How a tip's numbers are drawn; each form fits a different job.</summary>
public enum TipChartKind
{
    /// <summary>Change over time: weeks, days, hours in order.</summary>
    Line,
    /// <summary>Ranking with names as labels (projects, models), drawn horizontally.</summary>
    Bars,
    /// <summary>A handful of short categories side by side (weekdays).</summary>
    Column,
    /// <summary>Parts of one whole (shares that add up).</summary>
    Donut,
    /// <summary>One number against a target or limit.</summary>
    Meter,
}

public static partial class TipCharts
{
    public const int MaxDonutSlices = 6;

    /// <summary>
    /// The kind to draw: Claude's choice when the data supports it, otherwise inferred from the
    /// data's shape (one value → meter, time-like labels → line, long labels → bars, shares
    /// that add up → donut, short categories → column).
    /// </summary>
    public static TipChartKind Resolve(TipChart c)
    {
        if (c.Kind is { } k && Fits(k, c)) return k;
        if (c.Values.Count == 1) return TipChartKind.Meter;
        if (c.Values.Count >= 3 && c.Labels.All(IsTimeLabel)) return TipChartKind.Line;
        if (Fits(TipChartKind.Donut, c) && IsWhole(c)) return TipChartKind.Donut;
        if (c.Labels.Max(l => l.Length) > 6 || c.Values.Count > 8) return TipChartKind.Bars;
        return TipChartKind.Column;
    }

    public static TipChartKind? Parse(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "line" => TipChartKind.Line,
        "bars" or "bar" or "hbar" => TipChartKind.Bars,
        "column" or "columns" => TipChartKind.Column,
        "donut" or "pie" => TipChartKind.Donut,
        "meter" or "gauge" or "progress" => TipChartKind.Meter,
        _ => null,
    };

    private static bool Fits(TipChartKind k, TipChart c) => k switch
    {
        TipChartKind.Meter => c.Values.Count == 1,
        TipChartKind.Line => c.Values.Count >= 3,
        TipChartKind.Donut => c.Values.Count is >= 2 and <= MaxDonutSlices && c.Values.All(v => v >= 0) && c.Values.Sum() > 0 && c.Target is null,
        _ => c.Values.Count >= 2,
    };

    /// <summary>Shares of a whole: percentages that add up to about 100, or fractions to about 1.</summary>
    private static bool IsWhole(TipChart c)
    {
        var sum = c.Values.Sum();
        return c.Unit.Trim() == "%" ? sum is >= 95 and <= 105 : c.Values.All(v => v <= 1) && sum is >= 0.95 and <= 1.05;
    }

    private static bool IsTimeLabel(string label) => TimeLabel().IsMatch(label.Trim());

    // "Sep 4", "2026-09-18", "09/18", "10:00", "06", "W38", "Week 3"
    [GeneratedRegex(@"^((Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.? \d{1,2}|\d{4}-\d{2}(-\d{2})?|\d{1,2}/\d{1,2}|\d{1,2}(:\d{2})?( ?[ap]m)?|W(eek)? ?\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeLabel();
}
