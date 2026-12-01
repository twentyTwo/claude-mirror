using System.Collections.ObjectModel;
using ClaudeMirror.App.Services;
using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;

namespace ClaudeMirror.App.ViewModels;

public sealed record ProjectRow(string Name, string Tokens, string Cost, string Sessions, string LastUsed, string FullPath);
public sealed record ModelRow(string Model, string Tokens, string Cost, string Share);
public sealed record SessionRow(
    string Title, string Meta, string Started, string Duration, string Turns, string Tools,
    string Tokens, string PeakContext, string Cost, string SessionId)
{
    internal string SearchText { get; init; } = "";
}

public partial class MainViewModel : ObservableObject
{
    private readonly AnalysisEngine _engine;
    private readonly DispatcherQueueTimer _timer;
    private readonly LiveLimitsStore _liveLimitsStore = new(LiveLimitsStore.DefaultPath);
    private RateLimitInfo? _liveLimits;
    private DateTimeOffset _liveLimitsFetchedAt = DateTimeOffset.MinValue;
    private string _limitSourceText = "";
    private bool _weeklyAwaitingLive;

    private const string WaitingForLive = "waiting for live data";

    /// <summary>How long the plugin's reading counts as current: the plugin saves on every change while Claude Code runs.</summary>
    private static readonly TimeSpan PluginFreshFor = TimeSpan.FromMinutes(10);

    private enum LimitSource { Plugin, Live, ClaudeCodeCache }

    private static bool UnknownSinceReset(RateLimitInfo reading, DateTimeOffset now) =>
        reading.AsOf(now) is { } r && (r.FiveHourUnknownSinceReset || r.WeeklyUnknownSinceReset);

    [ObservableProperty] public partial bool IsLoading { get; private set; } = true;
    [ObservableProperty] public partial string AsOfText { get; private set; } = "Loading…";
    [ObservableProperty] public partial string FiveHourTokens { get; private set; } = "–";
    [ObservableProperty] public partial string FiveHourDetail { get; private set; } = "";
    [ObservableProperty] public partial string FiveHourBudgetText { get; private set; } = "no budget set";
    [ObservableProperty] public partial string SevenDayTokens { get; private set; } = "–";
    [ObservableProperty] public partial string SevenDayDetail { get; private set; } = "";
    [ObservableProperty] public partial string SevenDayBudgetText { get; private set; } = "no budget set";
    [ObservableProperty] public partial string TotalTokensText { get; private set; } = "–";
    [ObservableProperty] public partial string TotalDetail { get; private set; } = "";
    [ObservableProperty] public partial string TotalCostText { get; private set; } = "–";
    [ObservableProperty] public partial string TotalCostNote { get; private set; } = "";
    [ObservableProperty] public partial string PressureText { get; private set; } = "";
    [ObservableProperty] public partial string PressureToolTip { get; private set; } = "";
    [ObservableProperty] public partial StatusColors PressureColors { get; private set; } = AppTheme.Status.Unknown;
    [ObservableProperty] public partial string WindowTitle { get; private set; } = "Claude Mirror";
    [ObservableProperty] public partial string TierText { get; private set; } = "";
    [ObservableProperty] public partial string DataSourceText { get; private set; } = "";
    [ObservableProperty] public partial string LimitsSourceText { get; private set; } = "";
    [ObservableProperty] public partial ISeries[] DailySeries { get; private set; } = Array.Empty<ISeries>();
    [ObservableProperty] public partial ICartesianAxis[] DailyXAxes { get; private set; } = Array.Empty<ICartesianAxis>();
    [ObservableProperty] public partial ICartesianAxis[] DailyYAxes { get; private set; } = Array.Empty<ICartesianAxis>();
    [ObservableProperty] public partial IReadOnlyList<ProjectRow> Projects { get; private set; } = Array.Empty<ProjectRow>();
    [ObservableProperty] public partial IReadOnlyList<ModelRow> Models { get; private set; } = Array.Empty<ModelRow>();
    [ObservableProperty] public partial IReadOnlyList<SessionRow> Sessions { get; private set; } = Array.Empty<SessionRow>();
    [ObservableProperty] public partial string SessionFilter { get; set; } = "";
    [ObservableProperty] public partial string SessionsCountText { get; private set; } = "–";
    [ObservableProperty] public partial string SessionsCountCaption { get; private set; } = "";
    [ObservableProperty] public partial string AvgSessionDurationText { get; private set; } = "–";
    [ObservableProperty] public partial string AvgSessionTurnsText { get; private set; } = "–";
    [ObservableProperty] public partial string AvgSessionCostText { get; private set; } = "–";

    private IReadOnlyList<SessionRow> _allSessions = Array.Empty<SessionRow>();

    public UsagePressure? LastPressure { get; private set; }

    /// <summary>Light, dark or follow Windows; the window applies it, this only persists it.</summary>
    public AppThemePreference ThemePreference
    {
        get => _engine.Settings.Theme;
        set
        {
            if (value == _engine.Settings.Theme) return;
            _engine.Settings.Theme = value;
            _engine.Settings.Save();
        }
    }

    /// <summary>Accent and lead chart color; the window applies it, this only persists it.</summary>
    public AppColorTheme ColorTheme
    {
        get => _engine.Settings.ColorTheme;
        set
        {
            if (value == _engine.Settings.ColorTheme) return;
            _engine.Settings.ColorTheme = value;
            _engine.Settings.Save();
        }
    }

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _engine = new AnalysisEngine();
        DataSourceText = $"Data source: {_engine.ClaudeDirectory}";
        // The last live reading from a previous run; its age decides when to fetch again.
        _liveLimits = _liveLimitsStore.Load();
        if (_liveLimits is { } saved) _liveLimitsFetchedAt = saved.FetchedAt;
        InitInsights();

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(60);
        _timer.Tick += async (_, _) =>
        {
            if (!IsLoading) await RefreshAsync();
        };
        _timer.Start();

        AppTheme.Changed += OnThemeChanged;
    }

    /// <summary>Colors live in the code-built charts and badges, so a theme switch rebuilds them from the last data.</summary>
    private void OnThemeChanged()
    {
        PressureColors = AppTheme.Status.For(LastPressure?.State ?? UsagePressureState.Unknown);
        if (_lastSnapshot is { } s)
        {
            UpdateRuleInsights();
            BuildChart(s);
            BuildBreakdownCharts(s);
        }
        ApplyAiResult();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var snapshot = await Task.Run(() => _engine.Analyze());

            var now = snapshot.AsOf;

            // Three sources; the newest reading wins:
            // - the usage-band plugin's saved limits: current whenever Claude Code runs, no network call;
            // - Mirror's own fetch from Anthropic's usage endpoint, which is rate-limited (429);
            // - Claude Code's cachedUsageUtilization, which can be days old.
            var plugin = PluginLimitsReader.Read(_engine.ClaudeDirectory);
            var pluginFresh = plugin is not null && now - plugin.FetchedAt < PluginFreshFor && !UnknownSinceReset(plugin, now);

            // Ask Anthropic only when the plugin has nothing fresh: every 5 minutes, or at
            // once when a reset has passed since the newest reading made its percent unknown.
            var newestReading = new[] { plugin, _liveLimits }.Where(r => r is not null).MaxBy(r => r!.FetchedAt);
            var resetSinceReading = newestReading is not null && UnknownSinceReset(newestReading, now);
            if (!pluginFresh && (resetSinceReading || DateTimeOffset.Now - _liveLimitsFetchedAt > TimeSpan.FromMinutes(5)))
            {
                var live = await _engine.FetchLiveRateLimitsAsync();
                if (live is not null)
                {
                    _liveLimits = live;
                    _liveLimitsFetchedAt = DateTimeOffset.Now;
                    _liveLimitsStore.Save(live);
                }
            }

            var cached = snapshot.RateLimits;
            var best = new (RateLimitInfo? Info, LimitSource Source)[]
                {
                    (plugin, LimitSource.Plugin),
                    (_liveLimits, LimitSource.Live),
                    (cached, LimitSource.ClaudeCodeCache),
                }
                .Where(c => c.Info is not null)
                .OrderByDescending(c => c.Info!.FetchedAt)
                .FirstOrDefault();

            if (best.Info is { } info)
            {
                snapshot = snapshot with { RateLimits = info.AsOf(now) };
                var age = Age(info.FetchedAt, now);
                _limitSourceText = best.Source switch
                {
                    LimitSource.Plugin => $"From Claude Code via the usage-band plugin (updated {age} ago)",
                    LimitSource.Live when now - info.FetchedAt < TimeSpan.FromMinutes(10) => $"Live from Anthropic API (fetched {age} ago)",
                    LimitSource.Live => $"Last live reading, {age} old — waiting for Anthropic's API",
                    _ => $"From Claude Code cache ({age} old)" + (_liveLimits is null ? " — live fetch unavailable" : ""),
                };
            }
            else
            {
                _limitSourceText = "No rate limits found — using token budgets";
            }

            var pressure = _engine.Pressure(snapshot);
            ApplySnapshot(snapshot, pressure);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplySnapshot(UsageSnapshot s, UsagePressure p)
    {
        LastPressure = p;
        AsOfText = $"as of {s.AsOf.LocalDateTime:HH:mm:ss}";

        FiveHourTokens = Formatting.CompactTokens(s.FiveHourWindow.Totals.Total);
        FiveHourDetail = Detail(s.FiveHourWindow.Totals, s.FiveHourWindow.EstimatedCostUsd, s.FiveHourWindow.HasUnknownCost);

        SevenDayTokens = Formatting.CompactTokens(s.SevenDayWindow.Totals.Total);
        SevenDayDetail = Detail(s.SevenDayWindow.Totals, s.SevenDayWindow.EstimatedCostUsd, s.SevenDayWindow.HasUnknownCost);

        TotalTokensText = Formatting.CompactTokens(s.GrandTotal.Total);
        TotalDetail = Detail(s.GrandTotal, s.TotalEstimatedCostUsd, s.HasUnknownCost);
        TotalCostText = Formatting.CompactUsd(s.TotalEstimatedCostUsd) + (s.HasUnknownCost ? "+" : "");
        TotalCostNote = s.HasUnknownCost ? "some models have no price, so the real figure is higher" : "at API list prices";

        var rl = s.RateLimits;
        var live = rl is not null;
        LimitsSourceText = _limitSourceText.Length > 0 ? _limitSourceText : (live ? "From Claude Code cache" : "No rate limits found — using token budgets");

        if (live)
        {
            var fivePct = rl!.EffectiveFiveHourPercent;
            var fiveReset = rl.EffectiveFiveHourResetsAt;
            FiveHourBudgetText = fivePct is { } fp
                ? $"{fp}% · {ResetText(fiveReset, s.AsOf, unknown: "no window running")}"
                : rl.FiveHourUnknownSinceReset ? $"reset since the last reading · {WaitingForLive}" : "no 5-hour data";
            FiveHourDetail += ResetLine(fiveReset);

            var weekPct = rl.EffectiveSevenDayPercent;
            var weekReset = rl.EffectiveSevenDayResetsAt;
            SevenDayBudgetText = weekPct is { } wp
                ? $"{wp}% · {ResetText(weekReset, s.AsOf, unknown: "reset time unknown")}"
                : rl.WeeklyUnknownSinceReset ? $"reset since the last reading · {WaitingForLive}" : "no weekly data";
            SevenDayDetail += ResetLine(weekReset);
        }
        else
        {
            FiveHourBudgetText = BudgetText(p.FiveHourFraction, _engine.Settings.FiveHourTokenBudget);
            SevenDayBudgetText = BudgetText(p.WeeklyFraction, _engine.Settings.WeeklyTokenBudget);
        }

        TierText = $"Plan tier: {s.UserRateLimitTier ?? s.OrganizationRateLimitTier ?? "unknown"}";

        // Tooltip before text: the window applies both when the text changes, and the
        // text carries the time left, so it changes at least as often as the tooltip.
        PressureColors = AppTheme.Status.For(p.State);
        var parts = new List<string>(2);
        if (p.FiveHourFraction is { } five) parts.Add(LimitText.Pill("5h", five, p.FiveHourResetsAt, s.AsOf));
        else if (rl?.FiveHourUnknownSinceReset == true) parts.Add("5h ?");
        if (p.WeeklyFraction is { } week) parts.Add(LimitText.Pill("7d", week, p.WeeklyResetsAt, s.AsOf));
        else if (rl?.WeeklyUnknownSinceReset == true) parts.Add("7d ?");
        _weeklyAwaitingLive = rl?.WeeklyUnknownSinceReset == true;
        PressureToolTip = LimitText.ToolTip(p, s.AsOf);
        PressureText = parts.Count > 0 ? string.Join("  ·  ", parts) : "no limit data";

        if (live)
        {
            var fiveTxt = rl!.EffectiveFiveHourPercent is { } fp ? $"5h {fp}%" : null;
            var weekTxt = rl.EffectiveSevenDayPercent is { } wp ? $"7d {wp}%" : null;
            var parts2 = new[] { fiveTxt, weekTxt }.Where(t => t is not null).ToList();
            WindowTitle = parts2.Count > 0 ? $"Claude Mirror — {string.Join(" · ", parts2)}" : "Claude Mirror";
        }
        else
        {
            WindowTitle = p.WeeklyFraction is { } weekPct
                ? $"Claude Mirror — {weekPct:P0} of weekly budget"
                : p.FiveHourFraction is { } fivePct ? $"Claude Mirror — {fivePct:P0} of 5h budget" : "Claude Mirror";
        }

        _lastSnapshot = s;
        UpdateRuleInsights();
        UpdateAiFreshness();

        BuildChart(s);
        Projects = s.Projects.Select(pr => new ProjectRow(
            pr.DisplayName,
            Formatting.CompactTokens(pr.Totals.Total),
            pr.HasUnknownCost ? "n/a" : Formatting.CompactUsd(pr.EstimatedCostUsd),
            pr.Sessions.ToString(),
            pr.LastUsed.LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
            pr.FullPath)).ToList();

        var grandTotal = Math.Max(1, s.Models.Sum(m => m.Totals.Total));
        Models = s.Models
            .Where(m => !m.Model.StartsWith('<') && m.Totals.Total > 0)
            .Select(m => new ModelRow(
                m.Model,
                Formatting.CompactTokens(m.Totals.Total),
                m.HasUnknownCost ? "n/a" : Formatting.CompactUsd(m.EstimatedCostUsd),
                $"{(double)m.Totals.Total / grandTotal:P0}"))
            .ToList();

        BuildSessions(s);
        BuildBreakdownCharts(s);
    }

    partial void OnSessionFilterChanged(string value) => ApplySessionFilter();

    private void BuildSessions(UsageSnapshot s)
    {
        _allSessions = s.Sessions.Select(ss =>
        {
            var shortId = ss.SessionId.Length > 8 ? ss.SessionId[..8] : ss.SessionId;
            var meta = new[] { ss.ProjectDisplayName, ss.GitBranch is { } b ? "⎇ " + b : null, ShortModel(ss.PrimaryModel), shortId }
                .Where(x => !string.IsNullOrEmpty(x));
            var cacheRead = ss.Totals.Total > 0 ? (double)ss.Totals.CacheRead / ss.Totals.Total : 0;
            return new SessionRow(
                ss.Title ?? "Untitled session",
                string.Join("  ·  ", meta),
                ss.StartedAt.LocalDateTime.ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                DurationText(ss.Duration),
                ss.Messages.ToString("N0"),
                ss.ToolCalls.ToString("N0"),
                Formatting.CompactTokens(ss.Totals.Total),
                $"peak ctx {Formatting.CompactTokens(ss.PeakContextTokens)} · {cacheRead:P0} cache",
                ss.HasUnknownCost ? "n/a" : Formatting.CompactUsd(ss.EstimatedCostUsd),
                ss.SessionId)
            {
                SearchText = $"{ss.Title} {ss.ProjectDisplayName} {ss.GitBranch} {ss.PrimaryModel} {ss.SessionId}",
            };
        }).ToList();
        ApplySessionFilter();

        var recent = s.Sessions.Where(ss => ss.StartedAt >= s.AsOf.AddDays(-30)).ToList();
        SessionsCountText = recent.Count.ToString("N0");
        SessionsCountCaption = $"{s.Sessions.Count:N0} all time";
        AvgSessionDurationText = recent.Count > 0 ? DurationText(TimeSpan.FromTicks((long)recent.Average(x => x.Duration.Ticks))) : "–";
        AvgSessionTurnsText = recent.Count > 0 ? $"{recent.Average(x => x.Messages):N0}" : "–";
        AvgSessionCostText = recent.Count > 0 ? Formatting.CompactUsd(recent.Average(x => x.EstimatedCostUsd)) : "–";
    }

    private void ApplySessionFilter()
    {
        var f = SessionFilter.Trim();
        Sessions = f.Length == 0
            ? _allSessions
            : _allSessions.Where(r => r.SearchText.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static string DurationText(TimeSpan d) =>
        d.TotalMinutes < 1 ? "<1m"
        : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m"
        : d.TotalDays < 1 ? $"{(int)d.TotalHours}h {d.Minutes:D2}m"
        : $"{(int)d.TotalDays}d {d.Hours}h";

    /// <summary>"claude-opus-4-1-20250805" → "opus-4-1".</summary>
    internal static string ShortModel(string model)
    {
        var m = model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ? model[7..] : model;
        return System.Text.RegularExpressions.Regex.Replace(m, @"-\d{8}$", "");
    }

    private static string Detail(UsageTotals t, double cost, bool unknown) =>
        $"in {Formatting.CompactTokens(t.Input)} · out {Formatting.CompactTokens(t.Output)} · " +
        $"cache w {Formatting.CompactTokens(t.CacheCreation)} · cache r {Formatting.CompactTokens(t.CacheRead)} · " +
        $"~{(unknown ? cost.ToString("N2") + "+" : Formatting.CompactUsd(cost))}";

    private static string BudgetText(double? fraction, long budget) =>
        budget > 0 && fraction is { } f
            ? $"{f:P0} of {Formatting.CompactTokens(budget)} budget"
            : "no budget set";

    private static string Age(DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var age = now - fetchedAt;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}h {(int)age.Minutes}m"
            : $"{(int)age.TotalDays}d";
    }

    private static string ResetText(DateTimeOffset? resetsAt, DateTimeOffset now, string unknown) =>
        resetsAt is { } r ? $"resets in {Formatting.TimeLeft(r - now)}" : unknown;

    /// <summary>Tooltip line with the exact reset time, which the compact caption leaves out.</summary>
    private static string ResetLine(DateTimeOffset? resetsAt) =>
        resetsAt is { } r ? $"\nresets {r.LocalDateTime.ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}" : "";

    /// <summary>Daily tokens as an area: a trend over time, with idle days drawn as zero rather than skipped.</summary>
    private void BuildChart(UsageSnapshot s)
    {
        var byDay = s.Daily.ToDictionary(d => d.Date.Date, d => (double)d.Totals.Total);
        var last = s.AsOf.LocalDateTime.Date;
        var days = Enumerable.Range(0, 30).Select(i => last.AddDays(i - 29)).ToArray();
        var values = days.Select(d => byDay.TryGetValue(d, out var v) ? v : 0).ToArray();
        var labels = days.Select(d => d.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        DailySeries =
        [
            new LineSeries<double>
            {
                Values = values,
                Name = "Tokens",
                Stroke = new SolidColorPaint(Colors.Lead) { StrokeThickness = 2 },
                Fill = new SolidColorPaint(Colors.Lead.WithAlpha(0x40)),
                GeometrySize = 0,
                LineSmoothness = 0.2,
                YToolTipLabelFormatter = pt => Formatting.CompactTokens((long)pt.Coordinate.PrimaryValue) + " tokens",
            },
        ];
        DailyXAxes =
        [
            // A label every 5 days is enough to place a point in time; no rotated labels.
            new Axis
            {
                Labeler = v => (int)Math.Round(v) is var i && i >= 0 && i < labels.Length && (labels.Length - 1 - i) % 5 == 0 ? labels[i] : "",
                MinStep = 1, ForceStepToMin = true, TextSize = 11, ShowSeparatorLines = false,
                LabelsPaint = new SolidColorPaint(Colors.Text),
            },
        ];
        DailyYAxes =
        [
            new Axis
            {
                TextSize = 11, MinLimit = 0, Labeler = v => Formatting.CompactTokens((long)v),
                LabelsPaint = new SolidColorPaint(Colors.Text), SeparatorsPaint = new SolidColorPaint(Colors.Grid) { StrokeThickness = 1 },
            },
        ];
    }
}
