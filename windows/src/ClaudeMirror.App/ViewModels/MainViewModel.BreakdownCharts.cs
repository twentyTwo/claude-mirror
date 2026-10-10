using System.Globalization;
using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveChartsCore;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;

namespace ClaudeMirror.App.ViewModels;

/// <summary>Projects and Models page charts: last-30-day cost share, daily cost stacked by entity, cost per turn.</summary>
public partial class MainViewModel
{
    /// <summary>Entities shown by name; the rest fold into "Other" (categorical slots are never cycled).</summary>
    private const int TopEntities = 5;

    [ObservableProperty] public partial ISeries[] ProjectShareSeries { get; private set; } = [];
    [ObservableProperty] public partial ISeries[] ProjectDailySeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectDailyXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ProjectDailyYAxes { get; private set; } = [];

    [ObservableProperty] public partial ISeries[] ModelShareSeries { get; private set; } = [];
    [ObservableProperty] public partial ISeries[] ModelDailySeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ModelDailyXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ModelDailyYAxes { get; private set; } = [];
    [ObservableProperty] public partial ISeries[] ModelPerTurnSeries { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ModelPerTurnXAxes { get; private set; } = [];
    [ObservableProperty] public partial ICartesianAxis[] ModelPerTurnYAxes { get; private set; } = [];
    [ObservableProperty] public partial double ModelPerTurnHeight { get; private set; } = 200;

    private void BuildBreakdownCharts(UsageSnapshot s)
    {
        var from = s.AsOf.ToLocalTime().Date.AddDays(-29);
        var recent = s.Records
            .Where(r => r.Timestamp.ToLocalTime().Date >= from && !r.Model.StartsWith('<'))
            .Select(r => (Record: r, Cost: _engine.Cost.EstimateCost(r) ?? 0))
            .ToList();
        var days = Enumerable.Range(0, 30).Select(i => from.AddDays(i)).ToArray();

        // Projects
        var (projShare, projDaily) = Breakdown(recent, x => UsageProfile.ProjectName(x.Record), days);
        ProjectShareSeries = projShare;
        ProjectDailySeries = projDaily;
        ProjectDailyXAxes = [DayAxis(days)];
        ProjectDailyYAxes = [UsdAxis()];

        // Models
        var (modelShare, modelDaily) = Breakdown(recent, x => ShortModel(x.Record.Model), days);
        ModelShareSeries = modelShare;
        ModelDailySeries = modelDaily;
        ModelDailyXAxes = [DayAxis(days)];
        ModelDailyYAxes = [UsdAxis()];

        // Cost per turn, most expensive on top (rows are drawn bottom-up).
        var perTurn = recent
            .GroupBy(x => ShortModel(x.Record.Model))
            .Select(g => (Name: g.Key, PerTurn: g.Sum(x => x.Cost) / g.Count(), Turns: g.Count()))
            .Where(m => m.PerTurn > 0)
            .OrderBy(m => m.PerTurn)
            .TakeLast(8)
            .ToList();
        ModelPerTurnSeries =
        [
            new RowSeries<double>
            {
                Name = "Est. cost per turn",
                Values = perTurn.Select(m => m.PerTurn).ToArray(),
                Fill = new SolidColorPaint(Colors.Lead),
                Rx = 4,
                Ry = 4,
                MaxBarWidth = 22,
                XToolTipLabelFormatter = pt =>
                {
                    var m = perTurn[pt.Index];
                    return $"{Formatting.CompactUsd(m.PerTurn)} per turn · {m.Turns:N0} turns";
                },
            },
        ];
        ModelPerTurnXAxes = [UsdAxis()];
        ModelPerTurnYAxes = [new Axis
        {
            Labels = perTurn.Select(m => m.Name).ToArray(),
            TextSize = 12, LabelsPaint = Paint(Colors.Text), MinStep = 1, ForceStepToMin = true, ShowSeparatorLines = false,
        }];
        ModelPerTurnHeight = 60 + Math.Max(1, perTurn.Count) * 34;
    }

    /// <summary>
    /// Donut of each entity's share of cost plus daily cost stacked by entity. Both use the same
    /// top entities in the same slot order, so a color means the same thing in both charts.
    /// </summary>
    private static (ISeries[] Share, ISeries[] Daily) Breakdown(
        List<(UsageRecord Record, double Cost)> recent, Func<(UsageRecord Record, double Cost), string> key, DateTime[] days)
    {
        var groups = recent.GroupBy(key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Cost: g.Sum(x => x.Cost), Items: g.ToList()))
            .Where(g => g.Cost > 0)
            .OrderByDescending(g => g.Cost)
            .ToList();
        var total = groups.Sum(g => g.Cost);

        var entities = groups.Take(TopEntities)
            .Select((g, i) => (g.Name, g.Cost, g.Items, Color: Colors.Categorical[i]))
            .ToList();
        var rest = groups.Skip(TopEntities).ToList();
        if (rest.Count > 0)
            entities.Add(($"Other ({rest.Count})", rest.Sum(g => g.Cost), rest.SelectMany(g => g.Items).ToList(), Colors.Muted));

        var share = entities.Select(e => (ISeries)new PieSeries<double>
        {
            Name = Trim(e.Name),
            Values = [e.Cost],
            Fill = new SolidColorPaint(e.Color),
            Stroke = Paint(Colors.Surface, 2),
            InnerRadius = 58,
            HoverPushout = 6,
            ToolTipLabelFormatter = pt => $"{Formatting.CompactUsd(pt.Coordinate.PrimaryValue)} · {(total > 0 ? pt.Coordinate.PrimaryValue / total : 0):P0}",
        }).ToArray();

        var daily = entities.Select(e =>
        {
            var byDay = e.Items.GroupBy(x => x.Record.Timestamp.ToLocalTime().Date).ToDictionary(g => g.Key, g => g.Sum(x => x.Cost));
            return (ISeries)new StackedColumnSeries<double>
            {
                Name = Trim(e.Name),
                Values = days.Select(d => byDay.TryGetValue(d, out var c) ? c : 0).ToArray(),
                Fill = new SolidColorPaint(e.Color),
                Stroke = Paint(Colors.Surface, 1),
                MaxBarWidth = 18,
                Padding = 2,
                YToolTipLabelFormatter = pt => pt.Coordinate.PrimaryValue <= 0 ? "" : Formatting.CompactUsd(pt.Coordinate.PrimaryValue),
            };
        }).ToArray();

        return (share, daily);
    }

    private static string Trim(string name) => name.Length > 22 ? name[..21] + "…" : name;

    private static Axis DayAxis(DateTime[] days) => new()
    {
        Labels = days.Select((d, i) => i % 5 == 0 ? d.ToString("MMM d", CultureInfo.InvariantCulture) : "").ToArray(),
        TextSize = 11,
        LabelsPaint = Paint(Colors.Text),
        MinStep = 1,
        ForceStepToMin = true,
        ShowSeparatorLines = false,
    };

    private static Axis UsdAxis() => new()
    {
        MinLimit = 0,
        Labeler = v => Formatting.CompactUsd(v),
        TextSize = 11,
        LabelsPaint = Paint(Colors.Text),
        SeparatorsPaint = Paint(Colors.Grid, 1),
    };
}
