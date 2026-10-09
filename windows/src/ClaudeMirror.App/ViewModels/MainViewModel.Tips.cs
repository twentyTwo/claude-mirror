using ClaudeMirror.Core;
using LiveChartsCore;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;

namespace ClaudeMirror.App.ViewModels;

/// <summary>One of Claude's personalized tips as a compact card: one-liner, optional mini chart, up to two steps.</summary>
public sealed record TipRow(
    string Title, string Why, string Category, string ImpactLabel, Brush ImpactBrush,
    IReadOnlyList<string> Steps, string Expected, IReadOnlyList<string> Evidence)
{
    public string ChartTitle { get; init; } = "";
    public TipChartKind? Kind { get; init; }
    public ISeries[] Series { get; init; } = [];
    public ICartesianAxis[] XAxes { get; init; } = [];
    public ICartesianAxis[] YAxes { get; init; } = [];
    public IEnumerable<IChartElement> Sections { get; init; } = [];
    public double ChartHeight { get; init; } = 140;
    /// <summary>Meter only: the headline number and what it's measured against.</summary>
    public string MeterText { get; init; } = "";
    public string MeterCaption { get; init; } = "";

    public bool HasChart => Kind is not null;
    public bool IsPie => Kind == TipChartKind.Donut;
    public bool IsCartesian => Kind is not null and not TipChartKind.Donut;
    public bool IsMeter => Kind == TipChartKind.Meter;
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

    /// <summary>Draws the tip's numbers in the form that fits them: line, ranked bars, columns, donut or a meter.</summary>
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

        var kind = TipCharts.Resolve(c);
        row = row with { ChartTitle = c.Title, Kind = kind };
        return kind switch
        {
            TipChartKind.Line => Line(row, c, Format),
            TipChartKind.Bars => RankedBars(row, c, Format),
            TipChartKind.Donut => Donut(row, c, Format),
            TipChartKind.Meter => Meter(row, c, Format),
            _ => Columns(row, c, Format),
        };
    }

    private static TipRow Line(TipRow row, TipChart c, Func<double, string> format) => row with
    {
        Series = [new LineSeries<double>
        {
            Values = c.Values.ToArray(),
            Stroke = Paint(Colors.Blue, 2),
            Fill = new SolidColorPaint(Colors.Blue.WithAlpha(0x30)),
            GeometrySize = 8,
            GeometryStroke = Paint(Colors.Blue, 2),
            GeometryFill = Paint(Colors.Surface),
            LineSmoothness = 0.35,
            YToolTipLabelFormatter = pt => format(pt.Coordinate.PrimaryValue),
        }],
        XAxes = [CategoryAxis(Short(c.Labels))],
        YAxes = [ValueAxis(c, format)],
        Sections = c.Target is { } t ? [LimitLine(t, "target " + format(t))] : [],
    };

    /// <summary>Weekday-style categories; the largest carries the accent.</summary>
    private static TipRow Columns(TipRow row, TipChart c, Func<double, string> format)
    {
        var max = c.Values.Max();
        StackedColumnSeries<double> Part(bool top, SKColor color) => new()
        {
            Values = c.Values.Select(v => (v == max) == top ? v : 0).ToArray(),
            Fill = new SolidColorPaint(color),
            Rx = 3,
            Ry = 3,
            MaxBarWidth = 28,
            YToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? "" : format(pt.Coordinate.PrimaryValue),
        };
        return row with
        {
            Series = [Part(false, Colors.Blue), Part(true, Colors.Orange)],
            XAxes = [CategoryAxis(Short(c.Labels))],
            YAxes = [ValueAxis(c, format)],
            Sections = c.Target is { } t ? [LimitLine(t, "target " + format(t))] : [],
        };
    }

    /// <summary>A ranking read top-down, largest first, with names on the left.</summary>
    private static TipRow RankedBars(TipRow row, TipChart c, Func<double, string> format)
    {
        // Rows are drawn bottom-up, so sort ascending to put the largest on top.
        var items = c.Labels.Zip(c.Values).OrderBy(x => x.Second).ToList();
        var max = items[^1].Second;
        StackedRowSeries<double> Part(bool top, SKColor color) => new()
        {
            Values = items.Select(x => (x.Second == max) == top ? x.Second : 0).ToArray(),
            Fill = new SolidColorPaint(color),
            Rx = 3,
            Ry = 3,
            MaxBarWidth = 16,
            XToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? "" : format(pt.Coordinate.PrimaryValue),
        };
        var top = Math.Max(max, c.Target ?? 0);
        return row with
        {
            Series = [Part(false, Colors.Blue), Part(true, Colors.Orange)],
            XAxes = [new Axis
            {
                MinLimit = 0, MaxLimit = top > 0 ? top * 1.1 : null, MinStep = NiceStep(top * 1.1 / 3), ForceStepToMin = true,
                Labeler = format, TextSize = 10, LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
            }],
            YAxes = [new Axis
            {
                Labels = Short(items.Select(x => x.First).ToList(), 14),
                TextSize = 11, LabelsPaint = Paint(Colors.Text), MinStep = 1, ForceStepToMin = true, ShowSeparatorLines = false,
            }],
            Sections = c.Target is { } t ? [TargetLine(t, "target " + format(t))] : [],
            ChartHeight = 40 + items.Count * 26,
        };
    }

    /// <summary>Parts of one whole; slots take the categorical colors in fixed order.</summary>
    private static TipRow Donut(TipRow row, TipChart c, Func<double, string> format)
    {
        var total = c.Values.Sum();
        return row with
        {
            Series = c.Labels.Zip(c.Values).Select((x, i) => (ISeries)new PieSeries<double>
            {
                Name = $"{Short([x.First], 14)[0]}  {(total > 0 ? x.Second / total : 0):P0}",
                Values = [x.Second],
                Fill = new SolidColorPaint(Colors.Categorical[i]),
                Stroke = Paint(Colors.Surface, 2),
                InnerRadius = 34,
                HoverPushout = 4,
                ToolTipLabelFormatter = pt => format(pt.Coordinate.PrimaryValue),
            }).ToArray(),
            ChartHeight = 150,
        };
    }

    /// <summary>One number against its target: big figure plus a bullet bar with the target marked.</summary>
    private static TipRow Meter(TipRow row, TipChart c, Func<double, string> format)
    {
        var value = c.Values[0];
        var target = c.Target!.Value;
        var scale = Math.Max(value, target) * 1.15;
        if (c.Unit.Trim() == "%" && value <= 100 && target <= 100) scale = 100;
        var over = value > target;
        return row with
        {
            MeterText = format(value),
            MeterCaption = $"{c.Labels[0]} · target {format(target)}" + (over ? $" · {format(value - target)} over" : $" · {format(target - value)} to go"),
            Series = [new RowSeries<double>
            {
                Values = [value],
                Fill = new SolidColorPaint(over ? Colors.Orange : Colors.Blue),
                Rx = 4,
                Ry = 4,
                MaxBarWidth = 18,
                XToolTipLabelFormatter = pt => format(pt.Coordinate.PrimaryValue),
            }],
            XAxes = [new Axis
            {
                MinLimit = 0, MaxLimit = scale, MinStep = NiceStep(scale / 4), ForceStepToMin = true,
                // The zero label sits on the card edge and gets clipped; the bar's start says it anyway.
                Labeler = v => v == 0 ? "" : format(v), TextSize = 10, LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
            }],
            YAxes = [new Axis { Labels = [""], ShowSeparatorLines = false, TextSize = 1 }],
            Sections = [TargetLine(target, "target")],
            ChartHeight = 64,
        };
    }

    private static Axis ValueAxis(TipChart c, Func<double, string> format)
    {
        var top = Math.Max(c.Values.Max(), c.Target ?? 0);
        var low = Math.Min(0, c.Values.Min());
        return new Axis
        {
            MinLimit = low,
            MaxLimit = top > 0 ? top * 1.15 : null,
            // About three gridlines: a small chart can't fit more labels.
            MinStep = NiceStep((top * 1.15 - low) / 3),
            ForceStepToMin = true,
            Labeler = format,
            TextSize = 10,
            LabelsPaint = Paint(Colors.Text),
            SeparatorsPaint = Paint(Colors.Grid, 1),
        };
    }

    /// <summary>Vertical reference line for horizontal charts.</summary>
    private static RectangularSection TargetLine(double x, string label) => new()
    {
        Xi = x,
        Xj = x,
        Stroke = Paint(Colors.Text, 2),
        Label = label,
        LabelSize = 10,
        LabelPaint = Paint(Colors.Text),
    };

    private static string[] Short(IReadOnlyList<string> labels, int max = 10) =>
        labels.Select(l => l.Length > max ? l[..(max - 1)] + "…" : l).ToArray();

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
