using ClaudeMirror.App.Services;
using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;

namespace ClaudeMirror.App.ViewModels;

/// <summary>Dashboard companion: weekly headroom, weekday rhythm, idle hours and when to start a fresh context.</summary>
public partial class MainViewModel
{
    // Weekly headroom (hero card)
    [ObservableProperty] public partial string HeadroomHeadline { get; private set; } = "Your week";
    [ObservableProperty] public partial string HeadroomGuidance { get; private set; } = "Needs live limit data from Claude Code.";
    [ObservableProperty] public partial string HeadroomStatusText { get; private set; } = "";
    [ObservableProperty] public partial StatusColors HeadroomColors { get; private set; } = AppTheme.Status.Unknown;
    [ObservableProperty] public partial double HeadroomUsed { get; private set; }
    [ObservableProperty] public partial double HeadroomElapsed { get; private set; }
    [ObservableProperty] public partial string HeadroomUsedText { get; private set; } = "–";
    [ObservableProperty] public partial string HeadroomElapsedText { get; private set; } = "–";

    [ObservableProperty] public partial string WeekdayHeadline { get; private set; } = "Your weekly rhythm";
    [ObservableProperty] public partial string WeekdayGuidance { get; private set; } = "Appears after a week of activity.";
    [ObservableProperty] public partial string WeekdayChartTitle { get; private set; } = "Average usage by weekday";
    [ObservableProperty] public partial ISeries[] WeekdaySeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WeekdayXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] WeekdayYAxes { get; private set; } = [];

    [ObservableProperty] public partial string QuietHeadline { get; private set; } = "No idle stretch found";
    [ObservableProperty] public partial string QuietGuidance { get; private set; } =
        "Your activity is spread across the day — there's no 5-hour stretch you never use.";

    [ObservableProperty] public partial string ContextHeadline { get; private set; } = "When to start fresh";
    [ObservableProperty] public partial string ContextGuidance { get; private set; } = "Appears once you have a few sessions.";
    [ObservableProperty] public partial IReadOnlyList<string> ContextTechniques { get; private set; } =
        CoachEngine.FreshContextTechniques.Select((t, n) => $"{n + 1}.  {t}").ToList();
    [ObservableProperty] public partial bool HasGrowthChart { get; private set; }
    [ObservableProperty] public partial ISeries[] GrowthSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] GrowthXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] GrowthYAxes { get; private set; } = [];
    [ObservableProperty] public partial IEnumerable<IChartElement> GrowthSections { get; private set; } = [];

    private void BuildCoach(UsageProfile p)
    {
        var c = CoachEngine.Build(p, _engine.Cost);
        ApplyHeadroom(c.Headroom);
        ApplyWeekdays(c.Weekdays);

        if (c.Quiet is { } q)
        {
            QuietHeadline = q.Headline;
            QuietGuidance = q.Guidance;
        }

        if (c.Context is { } x)
        {
            ContextHeadline = x.Headline;
            ContextGuidance = x.Guidance;
        }
        BuildGrowthChart(c.Context);
    }

    private void ApplyHeadroom(WeeklyHeadroom? h)
    {
        if (h is null)
        {
            HeadroomHeadline = "Your week";
            HeadroomGuidance = _weeklyAwaitingLive
                ? "Your week reset after the last limit reading, so how much is left is unknown. Waiting for a live update from Anthropic."
                : "Needs live limit data from Claude Code — run Claude Code once to fill its usage cache.";
            HeadroomStatusText = "";
            HeadroomColors = AppTheme.Status.Unknown;
            HeadroomUsed = HeadroomElapsed = 0;
            HeadroomUsedText = HeadroomElapsedText = "–";
            return;
        }
        HeadroomHeadline = h.Headline;
        HeadroomGuidance = h.Guidance;
        var status = AppTheme.Status;
        (HeadroomStatusText, HeadroomColors) = h.Status switch
        {
            HeadroomStatus.Room => ("Room to use", status.Info),
            HeadroomStatus.Overpacing => ("Running hot", status.Warning),
            HeadroomStatus.Exhausted => ("Limit reached", status.High),
            _ => ("On track", status.Ok),
        };
        HeadroomUsed = Math.Min(100, h.UsedPercent);
        HeadroomElapsed = h.ElapsedFraction * 100;
        HeadroomUsedText = $"{h.UsedPercent:0}% of the weekly limit used";
        HeadroomElapsedText = $"{h.ElapsedFraction:P0} of the week gone · resets in {Formatting.TimeLeft(h.Left)}";
    }

    private void ApplyWeekdays(WeekdayPattern? w)
    {
        if (w is null)
        {
            WeekdaySeries = [];
            return;
        }
        WeekdayHeadline = w.Headline;
        WeekdayGuidance = w.Guidance;

        var calibrated = w.Days.All(d => d.AvgPercent is not null);
        var values = w.Days.Select(d => Math.Round(calibrated ? d.AvgPercent!.Value : d.Share * 100, 1)).ToArray();
        WeekdayChartTitle = calibrated ? "Average day · % of the weekly limit" : "Share of usage by weekday";
        var unit = calibrated ? "% of weekly limit on an average day" : "% of usage";
        WeekdaySeries = [Stacked("Usage", values, Colors.Lead, unit)];
        WeekdayXAxes = [CategoryAxis(w.Days.Select((d, i) =>
            i == w.Heaviest ? d.Label + " ▲" : i == w.Lightest ? d.Label + " ▼" : d.Label).ToArray())];
        WeekdayYAxes = [PercentAxis(null)];
    }

    private void BuildGrowthChart(ContextGuide? g)
    {
        HasGrowthChart = g is { Growth.Count: >= 2 };
        if (!HasGrowthChart) return;

        LineSeries<ObservablePoint> Line(string name, Func<ContextPoint, long> value, SkiaSharp.SKColor color) => new()
        {
            Name = name,
            Values = g!.Growth.Select(pt => new ObservablePoint(pt.Turn, value(pt))).ToArray(),
            Stroke = Paint(color, 2),
            Fill = null,
            GeometrySize = 8,
            GeometryStroke = Paint(color, 2),
            GeometryFill = Paint(Colors.Surface),
            LineSmoothness = 0.3,
            YToolTipLabelFormatter = pt => $"{Formatting.CompactTokens((long)pt.Coordinate.PrimaryValue)} context at turn {pt.Coordinate.SecondaryValue:0}",
        };

        GrowthSeries =
        [
            Line("Typical session (median)", pt => pt.Median, Colors.Lead),
            Line("Longer sessions (p75)", pt => pt.Upper, Colors.Second),
        ];
        GrowthXAxes = [new Axis
        {
            Name = "turn in session", NameTextSize = 11, NamePaint = Paint(Colors.Text),
            MinLimit = 1, TextSize = 11, LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
        }];
        GrowthYAxes = [new Axis
        {
            MinLimit = 0, Labeler = v => Formatting.CompactTokens((long)v), TextSize = 11,
            LabelsPaint = Paint(Colors.Text), SeparatorsPaint = Paint(Colors.Grid, 1),
        }];
        GrowthSections = [LimitLine(g!.FreshAtTokens, $"start fresh · {Formatting.CompactTokens(g.FreshAtTokens)}")];
    }
}
