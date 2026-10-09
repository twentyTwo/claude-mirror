using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;

namespace ClaudeMirror.App.ViewModels;

public sealed record InsightRow(
    string Category, string Title, string Detail, string ImpactLabel, Brush ImpactBrush,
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

    private static readonly SolidColorBrush LowBrush = NewBrush(0xFF, 0x2B, 0x6C, 0xB0);

    private UsageSnapshot? _lastSnapshot;
    private AiInsightsResult? _aiResult;

    [ObservableProperty] public partial IReadOnlyList<InsightRow> RuleInsights { get; private set; } = Array.Empty<InsightRow>();
    [ObservableProperty] public partial IReadOnlyList<TipRow> TipsLeft { get; private set; } = Array.Empty<TipRow>();
    [ObservableProperty] public partial IReadOnlyList<TipRow> TipsRight { get; private set; } = Array.Empty<TipRow>();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAiSummary))] public partial string AiSummary { get; private set; } = "";
    public bool HasAiSummary => AiSummary.Length > 0;
    [ObservableProperty] public partial string AiStatusText { get; private set; } = "";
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
        var profile = UsageProfile.Build(_lastSnapshot, _engine.Cost);
        RuleInsights = InsightsEngine.Analyze(profile, _engine.Cost, _engine.Settings.Plan).Select(ToRow).ToList();
        BuildInsightCharts(profile);
        BuildCoach(profile);
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task AnalyzeWithClaudeAsync(CancellationToken ct)
    {
        if (_lastSnapshot is not { } snapshot) return;
        IsAiRunning = true;
        HasAiError = false;
        AiErrorText = "";
        AiStatusText = $"Asking Claude ({_engine.Settings.InsightsModel})… this usually takes about a minute.";
        try
        {
            var plan = _engine.Settings.Plan;
            var prompt = await Task.Run(() =>
            {
                var profile = UsageProfile.Build(snapshot, _engine.Cost);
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
        if (_aiResult is not { } r)
        {
            AiSummary = "";
            TipsLeft = TipsRight = Array.Empty<TipRow>();
            AiStatusText = "Not generated yet.";
            return;
        }
        AiSummary = r.Summary;
        // Two columns, filled alternately so the highest-impact tips sit on top of both.
        var tips = r.Tips.OrderByDescending(t => t.Impact).Select(ToTip).ToList();
        TipsLeft = tips.Where((_, i) => i % 2 == 0).ToList();
        TipsRight = tips.Where((_, i) => i % 2 == 1).ToList();
        var cost = r.CostUsd is { } c ? $" · ~{Formatting.CompactUsd(c)} at API prices" : "";
        AiStatusText = $"Generated {r.GeneratedAt.LocalDateTime:yyyy-MM-dd HH:mm} with {r.Model}{cost}";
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
        i.Impact switch
        {
            InsightImpact.High => HighBrush,
            InsightImpact.Medium => WarningBrush,
            InsightImpact.Low => LowBrush,
            _ => UnknownBrush,
        },
        i.Evidence.Select(e => "•  " + e).ToList(),
        i.Actions.Take(3).Select((a, n) => $"{n + 1}.  {a}").ToList(),
        i.Expected ?? "",
        i.Actions.FirstOrDefault() ?? "");
}
