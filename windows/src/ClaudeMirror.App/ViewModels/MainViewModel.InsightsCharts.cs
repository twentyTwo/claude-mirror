using System.Globalization;
using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml;
using SkiaSharp;

namespace ClaudeMirror.App.ViewModels;

/// <summary>
/// Chart colors per theme from the validated dataviz reference palette. Blue/Orange/Aqua are categorical
/// slots 1-3 (all-pairs pass in both modes); <see cref="Heat"/> is the activity-grid scale (empty cell + 4 ordinal
/// blue steps, lightest/darkest clamped to stay visible on the card); <see cref="Categorical"/> is the full fixed 8-slot order for
/// stacked/legend charts (adjacent pairs pass), assigned in order and never cycled — extras fold into Muted "Other".
/// </summary>
public sealed record ChartPalette(SKColor Blue, SKColor Orange, SKColor Aqua, SKColor Muted, SKColor Text, SKColor Grid, SKColor Surface, SKColor[] Heat, SKColor[] Categorical)
{
    public static ChartPalette ForTheme(bool dark) => dark
        ? new(new(0x39, 0x87, 0xE5), new(0xD9, 0x59, 0x26), new(0x19, 0x9E, 0x70), new(0x6B, 0x6A, 0x66),
              new(0xC3, 0xC2, 0xB7), new(0x3A, 0x3A, 0x37), new(0x2B, 0x2B, 0x2B),
              [new(0x3A, 0x3D, 0x42), new(0x18, 0x4F, 0x95), new(0x2A, 0x78, 0xD6), new(0x6D, 0xA7, 0xEC), new(0xB7, 0xD3, 0xF6)],
              [new(0x39, 0x87, 0xE5), new(0xD9, 0x59, 0x26), new(0x19, 0x9E, 0x70), new(0xC9, 0x85, 0x00),
               new(0xD5, 0x51, 0x81), new(0x00, 0x83, 0x00), new(0x90, 0x85, 0xE9), new(0xE6, 0x67, 0x67)])
        : new(new(0x2A, 0x78, 0xD6), new(0xEB, 0x68, 0x34), new(0x1B, 0xAF, 0x7A), new(0xB8, 0xB7, 0xB2),
              new(0x52, 0x51, 0x4E), new(0xE5, 0xE4, 0xE0), new(0xFF, 0xFF, 0xFF),
              [new(0xEB, 0xED, 0xF0), new(0x86, 0xB6, 0xEF), new(0x39, 0x87, 0xE5), new(0x1C, 0x5C, 0xAB), new(0x0D, 0x36, 0x6B)],
              [new(0x2A, 0x78, 0xD6), new(0xEB, 0x68, 0x34), new(0x1B, 0xAF, 0x7A), new(0xED, 0xA1, 0x00),
               new(0xE8, 0x7B, 0xA4), new(0x00, 0x83, 0x00), new(0x4A, 0x3A, 0xA7), new(0xE3, 0x49, 0x48)]);
}

/// <summary>Dashboard KPI tiles and limit/rhythm/context charts, plus the Projects page project×model chart, built from the usage profile.</summary>
public partial class MainViewModel
{
    public static readonly ChartPalette Colors = ChartPalette.ForTheme(Application.Current.RequestedTheme == ApplicationTheme.Dark);

    // KPI tiles
    [ObservableProperty] public partial string KpiWeeklyText { get; private set; } = "–";
    [ObservableProperty] public partial string KpiWeeklyCaption { get; private set; } = "";
    [ObservableProperty] public partial double KpiWeeklyValue { get; private set; }
    [ObservableProperty] public partial string KpiOpusText { get; private set; } = "–";
    [ObservableProperty] public partial double KpiOpusValue { get; private set; }
    [ObservableProperty] public partial string KpiContextText { get; private set; } = "–";
    [ObservableProperty] public partial double KpiContextValue { get; private set; }

    // Charts
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoWeeklyChart))] public partial bool HasWeeklyChart { get; private set; }
    public bool NoWeeklyChart => !HasWeeklyChart;
    [ObservableProperty] public partial ISeries[] WeeklySeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WeeklyXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WeeklyYAxes { get; private set; } = [];
    [ObservableProperty] public partial IEnumerable<IChartElement> WeeklySections { get; private set; } = [];

    [ObservableProperty] public partial bool HasWindowsChart { get; private set; }
    [ObservableProperty] public partial string WindowsTitle { get; private set; } = "";
    [ObservableProperty] public partial ISeries[] WindowsSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WindowsXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WindowsYAxes { get; private set; } = [];
    [ObservableProperty] public partial IEnumerable<IChartElement> WindowsSections { get; private set; } = [];

    /// <summary>Turns per [weekday Mon=0][hour], drawn as a contribution-style grid on the Dashboard.</summary>
    [ObservableProperty] public partial int[][] RhythmGrid { get; private set; } = [];
    [ObservableProperty] public partial string RhythmSummary { get; private set; } = "";

    [ObservableProperty] public partial ISeries[] ProjectsSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectsXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectsYAxes { get; private set; } = [];
    [ObservableProperty] public partial double ProjectsChartHeight { get; private set; } = 200;

    [ObservableProperty] public partial ISeries[] ContextSeries { get; private set; } = [];

    private void BuildInsightCharts(UsageProfile p)
    {
        BuildKpis(p);
        BuildWeeklyChart(p);
        BuildWindowsChart(p);
        BuildRhythmChart(p);
        BuildProjectsChart(p);
        BuildContextChart(p);
    }

    private void BuildKpis(UsageProfile p)
    {
        var completed = p.CompletedWeeks;
        if (completed.Count > 0)
        {
            var avg = completed.Average(w => w.EstimatedPercent!.Value);
            KpiWeeklyText = $"{avg:0}%";
            KpiWeeklyCaption = $"avg week · last {completed.Count} wk";
            KpiWeeklyValue = Math.Min(100, avg);
        }
        else
        {
            KpiWeeklyText = "–";
            KpiWeeklyCaption = "needs live limit data";
            KpiWeeklyValue = 0;
        }

        KpiOpusText = $"{p.OpusShare * 100:0}%";
        KpiOpusValue = p.OpusShare * 100;
        KpiContextText = $"{p.LargeContextShare * 100:0}%";
        KpiContextValue = p.LargeContextShare * 100;
    }

    private static double? Projected(UsageProfile p)
    {
        if (p.CurrentWeek is not { EstimatedPercent: { } cur } week) return null;
        var elapsed = (p.AsOf - week.Start) / UsageProfile.Week;
        return elapsed >= 0.1 ? cur / elapsed : null;
    }

    private void BuildWeeklyChart(UsageProfile p)
    {
        HasWeeklyChart = p.Weeks.Count > 0 && p.Weeks.All(w => w.EstimatedPercent is not null);
        if (!HasWeeklyChart) return;

        var used = p.Weeks.Select(w => w.EstimatedPercent!.Value).ToArray();
        var proj = Projected(p);
        var rest = p.Weeks.Select(w => w.IsCurrent && proj is { } pr ? Math.Max(0, pr - w.EstimatedPercent!.Value) : 0).ToArray();
        var labels = p.Weeks.Select(w => w.IsCurrent ? "This week" : w.Start.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)).ToArray();

        WeeklySeries =
        [
            Stacked("Used", used, Colors.Blue, "% of weekly limit"),
            Stacked("Projected by reset", rest, Colors.Blue.WithAlpha(0x55), "% more at current pace"),
        ];
        WeeklyXAxes = [CategoryAxis(labels)];
        WeeklyYAxes = [PercentAxis(Math.Max(110, Math.Ceiling((used.Zip(rest, (a, b) => a + b).Max() + 10) / 10) * 10))];
        WeeklySections = [LimitLine(100, "weekly limit")];
    }

    private void BuildWindowsChart(UsageProfile p)
    {
        var blocks = p.FiveHourBlocks;
        HasWindowsChart = blocks.Count > 0;
        if (!HasWindowsChart) return;

        var labels = blocks.Select(b => b.Start.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)).ToArray();
        if (p.FiveHourCalibrated)
        {
            var values = blocks.Select(b => b.EstimatedPercent!.Value).ToArray();
            WindowsTitle = "5-hour windows · last 7 days";
            WindowsSeries =
            [
                Dots("Under 90%", values, v => v < 90, Colors.Blue, v => $"{v:0.#}% of 5-hour limit"),
                Dots("90%+ (near limit)", values, v => v >= 90, Colors.Orange, v => $"{v:0.#}% of 5-hour limit"),
            ];
            WindowsYAxes = [PercentAxis(Math.Max(110, Math.Ceiling((values.Max() + 10) / 10) * 10))];
            WindowsSections = [LimitLine(100, "5-hour limit")];
        }
        else
        {
            WindowsTitle = "5-hour windows · last 7 days (API-price estimate)";
            WindowsSeries = [Dots("Usage", blocks.Select(b => b.CostUsd).ToArray(), _ => true, Colors.Blue, Formatting.CompactUsd)];
            WindowsYAxes = [new Axis { MinLimit = 0, Labeler = v => Formatting.CompactUsd(v), TextSize = 11, LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1) }];
            WindowsSections = [];
        }
        WindowsXAxes = [CategoryAxis(labels, rotate: labels.Length > 8)];
    }

    private void BuildRhythmChart(UsageProfile p)
    {
        RhythmGrid = p.TurnsByWeekdayHour;
        var total = p.TurnsByWeekdayHour.Sum(row => row.Sum());
        if (total == 0)
        {
            RhythmSummary = "No turns in the last 30 days";
            return;
        }
        var (wd, h) = Enumerable.Range(0, 7).SelectMany(d => Enumerable.Range(0, 24).Select(x => (d, x)))
            .MaxBy(c => p.TurnsByWeekdayHour[c.d][c.x]);
        var day = CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames[(wd + 1) % 7];
        RhythmSummary = $"{total:N0} turns in the last 30 days · busiest hour: {day} {h:00}:00";
    }

    private void BuildProjectsChart(UsageProfile p)
    {
        // Largest project on top: rows are drawn bottom-up.
        var top = p.Projects.Take(6).Reverse().ToList();
        double[] Part(Func<ProjectProfile, double> share) => top.Select(x => Math.Round(x.Share * share(x) * 100, 1)).ToArray();

        ProjectsSeries =
        [
            Row("Opus", Part(x => x.OpusShare), Colors.Blue),
            Row("Sonnet", Part(x => x.SonnetShare), Colors.Orange),
            Row("Other", Part(x => Math.Max(0, 1 - x.OpusShare - x.SonnetShare)), Colors.Aqua),
        ];
        ProjectsXAxes = [new Axis { MinLimit = 0, Labeler = v => $"{v:0}%", TextSize = 11, LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1) }];
        ProjectsYAxes = [new Axis
        {
            Labels = top.Select(x => x.Name.Length > 18 ? x.Name[..17] + "…" : x.Name).ToArray(),
            TextSize = 12, LabelsPaint = Paint(Colors.Text), MinStep = 1, ForceStepToMin = true, ShowSeparatorLines = false,
        }];
        ProjectsChartHeight = 70 + top.Count * 34;
    }

    /// <summary>
    /// Shares of usage by context size as a donut: the buckets are parts of one whole. Under 150K in
    /// muted steps, 150K+ in orange steps, lightest to darkest as context grows.
    /// </summary>
    private void BuildContextChart(UsageProfile p)
    {
        var buckets = p.ContextBuckets;
        SKColor[] light = [Colors.Muted.WithAlpha(0x80), Colors.Muted];
        SKColor[] heavy = [Colors.Orange.WithAlpha(0x80), Colors.Orange.WithAlpha(0xC0), Colors.Orange];
        int l = 0, h = 0;
        ContextSeries = buckets.Select(b =>
        {
            var color = b.MinTokens < UsageProfile.LargeContextTokens ? light[Math.Min(l++, light.Length - 1)] : heavy[Math.Min(h++, heavy.Length - 1)];
            return (ISeries)new PieSeries<double>
            {
                Name = $"{b.Label}  {b.Share:P0}",
                Values = [Math.Round(b.Share * 100, 1)],
                Fill = new SolidColorPaint(color),
                Stroke = Paint(Colors.Surface, 2),
                InnerRadius = 60,
                HoverPushout = 5,
                ToolTipLabelFormatter = pt => $"{pt.Coordinate.PrimaryValue:0.#}% of usage · {b.Turns:N0} turns",
            };
        }).ToArray();
    }

    // ── Building blocks ──────────────────────────────────────────────────────

    private static StackedColumnSeries<double> Stacked(string name, double[] values, SKColor color, string? unit, bool usd = false) => new()
    {
        Name = name,
        Values = values,
        Fill = new SolidColorPaint(color),
        Rx = 4,
        Ry = 4,
        MaxBarWidth = 44,
        YToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? ""
            : usd ? Formatting.CompactUsd(pt.Coordinate.PrimaryValue)
            : $"{pt.Coordinate.PrimaryValue:0.#}{(unit is null ? "" : " " + unit)}",
    };

    /// <summary>One dot per item, at its index on a category axis; items failing the filter are left out.</summary>
    private static ScatterSeries<ObservablePoint> Dots(string name, double[] values, Func<double, bool> include, SKColor color, Func<double, string> format) => new()
    {
        Name = name,
        Values = values.Select((v, i) => (v, i)).Where(x => include(x.v)).Select(x => new ObservablePoint(x.i, x.v)).ToArray(),
        GeometrySize = 13,
        Fill = new SolidColorPaint(color),
        Stroke = Paint(Colors.Surface, 2),
        YToolTipLabelFormatter = pt => format(pt.Coordinate.PrimaryValue),
    };

    private static StackedRowSeries<double> Row(string name, double[] values, SKColor color) => new()
    {
        Name = name,
        Values = values,
        Fill = new SolidColorPaint(color),
        Rx = 4,
        Ry = 4,
        MaxBarWidth = 22,
        XToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? "" : $"{pt.Coordinate.PrimaryValue:0.#}% of all usage",
    };

    private static Axis CategoryAxis(string[] labels, bool rotate = false) => new()
    {
        Labels = labels,
        TextSize = 11,
        LabelsRotation = rotate ? 45 : 0,
        LabelsPaint = Paint(Colors.Text),
        MinStep = 1,
        ForceStepToMin = true,
        ShowSeparatorLines = false,
    };

    private static Axis PercentAxis(double? max) => new()
    {
        MinLimit = 0,
        MaxLimit = max,
        Labeler = v => $"{v:0}%",
        TextSize = 11,
        LabelsPaint = Paint(Colors.Text),
        SeparatorsPaint = Paint(Colors.Grid, 1),
    };

    private static RectangularSection LimitLine(double y, string label) => new()
    {
        Yi = y,
        Yj = y,
        Stroke = Paint(Colors.Text, 1),
        Label = label,
        LabelSize = 11,
        LabelPaint = Paint(Colors.Text),
    };

    private static SolidColorPaint Paint(SKColor color, float? stroke = null) =>
        stroke is { } s ? new SolidColorPaint(color) { StrokeThickness = s } : new SolidColorPaint(color);
}
