using ClaudeMirror.Core;
using LiveChartsCore;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml.Media;

namespace ClaudeMirror.App.ViewModels;

/// <summary>One of Claude's personalized tips as a compact card: one-liner, optional mini chart, up to two steps.</summary>
public sealed record TipRow(
    string Title, string Why, string Category, string ImpactLabel, Brush ImpactBrush,
    IReadOnlyList<string> Steps, string Expected, IReadOnlyList<string> Evidence)
{
    public string ChartTitle { get; init; } = "";
    public ISeries[] Series { get; init; } = [];
    public ICartesianAxis[] XAxes { get; init; } = [];
    public ICartesianAxis[] YAxes { get; init; } = [];
    public IEnumerable<IChartElement> Sections { get; init; } = [];

    public bool HasChart => Series.Length > 0;
    public bool HasWhy => Why.Length > 0;
    public bool HasExpected => Expected.Length > 0;
    public bool HasEvidence => Evidence.Count > 0;
}

/// <summary>Personalized tips page: Claude's tips, trimmed to the essentials and drawn as charts where they come with data.</summary>
public partial class MainViewModel
{
    private const int MaxSteps = 2;
    private const int MaxEvidence = 3;

    private static TipRow ToTip(Insight i)
    {
        var row = new TipRow(
            i.Title,
            FirstSentence(i.Detail),
            i.Category,
            i.Impact switch { InsightImpact.High => "High", InsightImpact.Medium => "Medium", InsightImpact.Low => "Low", _ => "Info" },
            i.Impact switch { InsightImpact.High => HighBrush, InsightImpact.Medium => WarningBrush, InsightImpact.Low => LowBrush, _ => UnknownBrush },
            i.Actions.Take(MaxSteps).ToList(),
            FirstSentence(i.Expected ?? ""),
            i.Evidence.Take(MaxEvidence).Select(e => "•  " + e).ToList());
        return i.Chart is { } c ? WithChart(row, c) : row;
    }

    private static TipRow WithChart(TipRow row, TipChart c)
    {
        var unit = c.Unit.Trim();
        string Format(double v) => unit switch
        {
            "$" or "usd" or "USD" => v == 0 ? "$0" : Math.Abs(v) >= 100 ? $"${v:N0}" : Formatting.CompactUsd(v),
            "%" => $"{v:0.#}%",
            "tok" or "tokens" => Formatting.CompactTokens((long)v),
            "" => Number(v),
            _ => $"{Number(v)} {unit}",
        };
        static string Number(double v) => Math.Abs(v) >= 10_000 ? Formatting.CompactTokens((long)v) : $"{v:0.#}";
        // One series, so no legend; the highest bar carries the accent, the rest stay blue.
        var max = c.Values.Max();
        var highlight = c.Values.Select(v => v == max ? v : 0).ToArray();
        var rest = c.Values.Select(v => v == max ? 0 : v).ToArray();
        StackedColumnSeries<double> Bars(double[] values, SkiaSharp.SKColor color) => new()
        {
            Values = values,
            Fill = new SolidColorPaint(color),
            Rx = 3,
            Ry = 3,
            MaxBarWidth = 28,
            YToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? "" : Format(pt.Coordinate.PrimaryValue),
        };

        var top = Math.Max(max, c.Target ?? 0);
        var low = Math.Min(0, c.Values.Min());
        return row with
        {
            ChartTitle = c.Title,
            Series = [Bars(rest, Colors.Blue), Bars(highlight, Colors.Orange)],
            XAxes = [CategoryAxis(c.Labels.Select(l => l.Length > 10 ? l[..9] + "…" : l).ToArray())],
            YAxes = [new Axis
            {
                MinLimit = low,
                MaxLimit = top > 0 ? top * 1.15 : null,
                // About three gridlines: a small chart can't fit more labels.
                MinStep = NiceStep((top * 1.15 - low) / 3),
                ForceStepToMin = true,
                Labeler = Format,
                TextSize = 10,
                LabelsPaint = Paint(Colors.Text),
                SeparatorsPaint = Paint(Colors.Grid, 1),
            }],
            Sections = c.Target is { } t ? [LimitLine(t, "target " + Format(t))] : [],
        };
    }

    /// <summary>1, 2, 2.5 or 5 times a power of ten, at least the given raw step.</summary>
    private static double NiceStep(double raw)
    {
        if (raw <= 0 || !double.IsFinite(raw)) return 1;
        var pow = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
            if (m * pow >= raw) return m * pow;
        return 10 * pow;
    }

    /// <summary>Older cached tips were written long; keep the first sentence so cards stay scannable.</summary>
    private static string FirstSentence(string text)
    {
        text = text.Trim();
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end > 0 ? text[..(end + 1)] : text;
    }
}
