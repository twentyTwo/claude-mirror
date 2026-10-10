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
/// slots 1-3 (all-pairs pass in both modes); <see cref="Categorical"/> is the full fixed 8-slot order for
/// stacked/legend charts (adjacent pairs pass), assigned in order and never cycled — extras fold into Muted "Other".
/// </summary>
public sealed record ChartPalette(SKColor Blue, SKColor Orange, SKColor Aqua, SKColor Muted, SKColor Text, SKColor Grid, SKColor Surface, SKColor[] Categorical)
{
    public static ChartPalette ForTheme(bool dark) => dark
        ? new(new(0x39, 0x87, 0xE5), new(0xD9, 0x59, 0x26), new(0x19, 0x9E, 0x70), new(0x6B, 0x6A, 0x66),
              new(0xC3, 0xC2, 0xB7), new(0x3A, 0x3A, 0x37), new(0x2B, 0x2B, 0x2B),
              [new(0x39, 0x87, 0xE5), new(0xD9, 0x59, 0x26), new(0x19, 0x9E, 0x70), new(0xC9, 0x85, 0x00),
               new(0xD5, 0x51, 0x81), new(0x00, 0x83, 0x00), new(0x90, 0x85, 0xE9), new(0xE6, 0x67, 0x67)])
        : new(new(0x2A, 0x78, 0xD6), new(0xEB, 0x68, 0x34), new(0x1B, 0xAF, 0x7A), new(0xB8, 0xB7, 0xB2),
              new(0x52, 0x51, 0x4E), new(0xE5, 0xE4, 0xE0), new(0xFF, 0xFF, 0xFF),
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
    [ObservableProperty] public partial bool HasWeeklyNote { get; private set; }
    [ObservableProperty] public partial string WeeklyNote { get; private set; } = "";

    [ObservableProperty] public partial bool HasWindowsChart { get; private set; }
    [ObservableProperty] public partial string WindowsTitle { get; private set; } = "";
    [ObservableProperty] public partial ISeries[] WindowsSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WindowsXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WindowsYAxes { get; private set; } = [];
    [ObservableProperty] public partial IEnumerable<IChartElement> WindowsSections { get; private set; } = [];
    [ObservableProperty] public partial double WindowsChartHeight { get; private set; } = 230;
    /// <summary>A single series is named by the title; only the near-limit split needs a legend.</summary>
    [ObservableProperty] public partial LiveChartsCore.Measure.LegendPosition WindowsLegend { get; private set; } = LiveChartsCore.Measure.LegendPosition.Hidden;


    [ObservableProperty] public partial ISeries[] ProjectsSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectsXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectsYAxes { get; private set; } = [];
    [ObservableProperty] public partial double ProjectsChartHeight { get; private set; } = 200;

    [ObservableProperty] public partial ISeries[] ContextSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ContextXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ContextYAxes { get; private set; } = [];

    private void BuildInsightCharts(UsageProfile p)
    {
        BuildKpis(p);
        BuildWeeklyChart(p);
        BuildWindowsChart(p);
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
        // Earlier weeks are only estimated once the current week is high enough to calibrate against;
        // until then (e.g. right after a reset) show the current week alone rather than nothing.
        var weeks = p.Weeks.Where(w => w.EstimatedPercent is not null).ToList();
        HasWeeklyChart = weeks.Count > 0;
        HasWeeklyNote = HasWeeklyChart && weeks.Count < p.Weeks.Count;
        WeeklyNote = HasWeeklyNote
            ? $"Earlier weeks appear once a limit reading of {UsageProfile.MinCalibrationPercent}% or more is available — they're estimated from it."
            : "";
        if (!HasWeeklyChart) return;

        var used = weeks.Select(w => w.EstimatedPercent!.Value).ToArray();
        var proj = Projected(p);
        var rest = weeks.Select(w => w.IsCurrent && proj is { } pr ? Math.Max(0, pr - w.EstimatedPercent!.Value) : 0).ToArray();
        var labels = weeks.Select(w => w.IsCurrent ? "This week" : w.Start.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)).ToArray();

        WeeklySeries =
        [
            Stacked("Used", used, Colors.Blue, "% of weekly limit"),
            Stacked("Projected by reset", rest, Colors.Blue.WithAlpha(0x55), "% more at current pace"),
        ];
        WeeklyXAxes = [CategoryAxis(labels)];
        WeeklyYAxes = [PercentAxis(Math.Max(110, Math.Ceiling((used.Zip(rest, (a, b) => a + b).Max() + 10) / 10) * 10))];
        WeeklySections = [LimitLine(100, "weekly limit")];
    }

    /// <summary>
    /// 5-hour windows as a timeline of horizontal bars, newest on top (rows are drawn bottom-up, so the
    /// oldest-first list lands right). Each row label carries the window's use, so no tooltip is needed;
    /// near-limit windows are orange.
    /// </summary>
    private void BuildWindowsChart(UsageProfile p)
    {
        var blocks = p.FiveHourBlocks;
        HasWindowsChart = blocks.Count > 0;
        if (!HasWindowsChart) return;

        string When(WindowBlock b) => b.Start.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        string[] labels;
        if (p.FiveHourCalibrated)
        {
            var values = blocks.Select(b => b.EstimatedPercent!.Value).ToArray();
            WindowsTitle = "5-hour windows · last 7 days · estimated % of the 5-hour limit";
            labels = blocks.Select(b => $"{When(b)} · {b.EstimatedPercent:0}%").ToArray();
            WindowsSeries = values.Any(v => v >= 90)
                ? [Timeline("Under 90%", values, v => v < 90, Colors.Blue), Timeline("90%+ (near limit)", values, v => v >= 90, Colors.Orange)]
                : [Timeline("Usage", values, _ => true, Colors.Blue)];
            var max = Math.Max(110, Math.Ceiling((values.Max() + 10) / 10) * 10);
            WindowsXAxes = [new Axis
            {
                MinLimit = 0, MaxLimit = max, MinStep = 25, ForceStepToMin = true, Labeler = v => $"{v:0}%", TextSize = 11,
                LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
            }];
            WindowsSections = [TargetLine(100, "5-hour limit")];
        }
        else
        {
            WindowsTitle = "5-hour windows · last 7 days · API-price estimate";
            labels = blocks.Select(b => $"{When(b)} · {Formatting.CompactUsd(b.CostUsd)}").ToArray();
            WindowsSeries = [Timeline("Usage", blocks.Select(b => b.CostUsd).ToArray(), _ => true, Colors.Blue)];
            WindowsXAxes = [new Axis
            {
                MinLimit = 0, Labeler = v => $"${v:N0}", TextSize = 11,
                LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
            }];
            WindowsSections = [];
        }
        WindowsYAxes = [new Axis
        {
            Labels = labels, TextSize = 11, LabelsPaint = Paint(Colors.Text),
            MinStep = 1, ForceStepToMin = true, ShowSeparatorLines = false,
        }];
        WindowsChartHeight = 70 + blocks.Count * 24;
        WindowsLegend = WindowsSeries.Length > 1 ? LiveChartsCore.Measure.LegendPosition.Top : LiveChartsCore.Measure.LegendPosition.Hidden;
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

    private void BuildContextChart(UsageProfile p)
    {
        var buckets = p.ContextBuckets;
        double Share(ContextBucket b) => Math.Round(b.Share * 100, 1);
        ContextSeries =
        [
            Stacked("Under 150K", buckets.Select(b => b.MinTokens < UsageProfile.LargeContextTokens ? Share(b) : 0).ToArray(), Colors.Muted, "% of usage"),
            Stacked("150K+ context", buckets.Select(b => b.MinTokens >= UsageProfile.LargeContextTokens ? Share(b) : 0).ToArray(), Colors.Orange, "% of usage"),
        ];
        ContextXAxes = [CategoryAxis(buckets.Select(b => b.Label).ToArray())];
        ContextYAxes = [PercentAxis(null)];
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

    /// <summary>One horizontal bar per item; items failing the filter are left empty so two series can share the rows.</summary>
    private static StackedRowSeries<double> Timeline(string name, double[] values, Func<double, bool> include, SKColor color) => new()
    {
        Name = name,
        Values = values.Select(v => include(v) ? v : 0).ToArray(),
        Fill = new SolidColorPaint(color),
        Rx = 3,
        Ry = 3,
        MaxBarWidth = 14,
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
