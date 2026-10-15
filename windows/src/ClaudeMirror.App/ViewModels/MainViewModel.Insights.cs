using ClaudeMirror.App.Services;
using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeMirror.App.ViewModels;

public sealed record InsightRow(
    string Category, string Title, string Detail, string ImpactLabel, StatusColors Impact,
    IReadOnlyList<string> Evidence, IReadOnlyList<string> Actions, string Expected, string NextStep)
{
    public bool HasNextStep => NextStep.Length > 0;
    public bool HasDetail => Detail.Length > 0;
    public bool HasEvidence => Evidence.Count > 0;
    public bool HasActions => Actions.Count > 0;
    public bool HasExpected => Expected.Length > 0;
    public bool HasMore => HasEvidence || HasDetail;
}

/// <summary>AI Insights page: local rule-based "what to do" plus on-demand personalized tips from the Claude Code CLI.</summary>
public partial class MainViewModel
{
    public static readonly string[] InsightsModels = ["sonnet", "haiku", "opus"];

    private UsageSnapshot? _lastSnapshot;
    private AiInsightsResult? _aiResult;

    [ObservableProperty] public partial IReadOnlyList<InsightRow> RuleInsights { get; private set; } = Array.Empty<InsightRow>();
    [ObservableProperty] public partial IReadOnlyList<TipRow> TipsLeft { get; private set; } = Array.Empty<TipRow>();
    [ObservableProperty] public partial IReadOnlyList<TipRow> TipsRight { get; private set; } = Array.Empty<TipRow>();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAiSummary))] public partial string AiSummary { get; private set; } = "";
    public bool HasAiSummary => AiSummary.Length > 0;
    /// <summary>The saved tips predate the current week (or are over a week old): prompt for a new analysis.</summary>
    [ObservableProperty] public partial bool AiTipsStale { get; private set; }
    // Freshness card: when the tips were generated, whether they still match the week, and how to refresh them.
    [ObservableProperty] public partial string AiFreshHeadline { get; private set; } = "";
    [ObservableProperty] public partial string AiFreshDetail { get; private set; } = "";
    [ObservableProperty] public partial string AiFreshPill { get; private set; } = "";
    [ObservableProperty] public partial StatusColors AiFreshColors { get; private set; } = AppTheme.Status.Info;
    [ObservableProperty] public partial string AiErrorText { get; private set; } = "";
    [ObservableProperty] public partial bool HasAiError { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAiIdle))] public partial bool IsAiRunning { get; private set; }
    public bool IsAiIdle => !IsAiRunning;
    [ObservableProperty] public partial int SelectedPlanIndex { get; set; }
    [ObservableProperty] public partial int SelectedInsightsModelIndex { get; set; }

    private void InitInsights()
    {
        SelectedPlanIndex = (int)_engine.Settings.Plan;
        SelectedInsightsModelIndex = Math.Max(0, Array.IndexOf(InsightsModels, _engine.Settings.InsightsModel));
        _aiResult = ClaudeInsightsClient.LoadCached();
        ApplyAiResult();
    }

    partial void OnSelectedPlanIndexChanged(int value)
    {
        var plan = Enum.IsDefined(typeof(SubscriptionPlan), value) ? (SubscriptionPlan)value : SubscriptionPlan.Unknown;
        if (plan == _engine.Settings.Plan) return;
        _engine.Settings.Plan = plan;
        _engine.Settings.Save();
        UpdateRuleInsights();
    }

    partial void OnSelectedInsightsModelIndexChanged(int value)
    {
        var model = InsightsModels[Math.Clamp(value, 0, InsightsModels.Length - 1)];
        if (model == _engine.Settings.InsightsModel) return;
        _engine.Settings.InsightsModel = model;
        _engine.Settings.Save();
    }

    private void UpdateRuleInsights()
    {
        if (_lastSnapshot is null) return;
        var profile = _engine.Profile(_lastSnapshot);
        RuleInsights = InsightsEngine.Analyze(profile, _engine.Cost, _engine.Settings.Plan).Select(ToRow).ToList();
        BuildInsightCharts(profile);
        BuildCoach(profile);
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task AnalyzeWithClaudeAsync(CancellationToken ct)
    {
        if (!IsPro || _lastSnapshot is not { } snapshot) return;
        IsAiRunning = true;
        AiTipsStale = false;
        HasAiError = false;
        AiErrorText = "";
        AiFreshHeadline = $"Asking Claude ({_engine.Settings.InsightsModel})…";
        AiFreshDetail = "This usually takes about a minute. Your current tips stay below until the new ones arrive.";
        AiFreshPill = "Analyzing";
        AiFreshColors = AppTheme.Status.Info;
        try
        {
            var plan = _engine.Settings.Plan;
            var prompt = await Task.Run(() =>
            {
                var profile = _engine.Profile(snapshot);
                var rules = InsightsEngine.Analyze(profile, _engine.Cost, plan);
                return ClaudeInsightsClient.BuildPrompt(ClaudeInsightsClient.BuildUsageSummary(profile, _engine.Cost, plan, rules));
            }, ct);
            var result = await new ClaudeInsightsClient(_engine.Settings.ClaudeCliPath).RunAsync(prompt, _engine.Settings.InsightsModel, ct);
            _aiResult = result;
            try { ClaudeInsightsClient.SaveCached(result); } catch (IOException) { }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user: keep the previous result.
        }
        catch (InvalidOperationException ex)
        {
            AiErrorText = ex.Message;
            HasAiError = true;
        }
        finally
        {
            IsAiRunning = false;
            ApplyAiResult();
        }
    }

    private void ApplyAiResult()
    {
        UpdateAiFreshness();
        if (_aiResult is not { } r)
        {
            AiSummary = "";
            TipsLeft = TipsRight = Array.Empty<TipRow>();
            return;
        }
        AiSummary = r.Summary;
        // Two columns, filled alternately so the highest-impact tips sit on top of both.
        var tips = r.Tips.OrderByDescending(t => t.Impact).Select(ToTip).ToList();
        TipsLeft = tips.Where((_, i) => i % 2 == 0).ToList();
        TipsRight = tips.Where((_, i) => i % 2 == 1).ToList();
    }

    /// <summary>Freshness card for the saved tips; re-evaluated on every refresh, since time and the week move on.</summary>
    private void UpdateAiFreshness()
    {
        if (IsAiRunning) { AiTipsStale = false; return; }
        const string refresh = "Press Analyze with Claude to refresh them with your latest usage.";
        if (_aiResult is not { } r)
        {
            AiTipsStale = false;
            AiFreshHeadline = "No tips yet";
            AiFreshDetail = "Press Analyze with Claude to get tips based on your last 30 days of usage.";
            AiFreshPill = "Not generated";
            AiFreshColors = AppTheme.Status.Info;
            return;
        }
        var now = DateTimeOffset.Now;
        var cost = r.CostUsd is { } c ? $" (~{Formatting.CompactUsd(c)} at API prices)" : "";
        var basis = $"Based on your usage up to then, with {r.Model}{cost}.";
        AiFreshHeadline = $"Generated {DayText(r.GeneratedAt, now)} · {AgoText(now - r.GeneratedAt)}";

        var reset = _lastSnapshot?.RateLimits?.EffectiveSevenDayResetsAt;
        AiTipsStale = r.IsStale(now, reset);
        if (AiTipsStale)
        {
            var why = reset is { } rs
                ? $"That was before your week reset on {UsageProfile.WeekStart(now, rs).LocalDateTime:ddd HH:mm}, so the weekly figures in them are old."
                : "That is more than a week back, so your usage has changed since.";
            AiFreshDetail = $"{why} {refresh}";
            AiFreshPill = "Out of date";
            AiFreshColors = AppTheme.Status.Warning;
        }
        else
        {
            AiFreshDetail = $"{basis} {refresh}";
            AiFreshPill = "Up to date";
            AiFreshColors = AppTheme.Status.Ok;
        }
    }

    private static string DayText(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.LocalDateTime;
        var days = (now.LocalDateTime.Date - local.Date).Days;
        var day = days == 0 ? "today" : days == 1 ? "yesterday" : local.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture);
        return $"{day} at {local:HH:mm}";
    }

    private static string AgoText(TimeSpan age)
    {
        static string N(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? N((int)age.TotalMinutes, "minute")
            : age.TotalDays < 1 ? N((int)age.TotalHours, "hour")
            : N((int)age.TotalDays, "day");
    }

    private static InsightRow ToRow(Insight i) => new(
        i.Category,
        i.Title,
        i.Detail,
        i.Impact switch
        {
            InsightImpact.High => "High impact",
            InsightImpact.Medium => "Medium",
            InsightImpact.Low => "Low",
            _ => "Info",
        },
        AppTheme.Status.For(i.Impact),
        i.Evidence.Select(e => "•  " + e).ToList(),
        i.Actions.Take(3).Select((a, n) => $"{n + 1}.  {a}").ToList(),
        i.Expected ?? "",
        i.Actions.FirstOrDefault() ?? "");
}
