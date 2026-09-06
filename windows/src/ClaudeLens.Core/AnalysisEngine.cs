namespace ClaudeLens.Core;

/// <summary>Facade the UI calls: loads settings + transcripts and produces a snapshot with limit pressure.</summary>
public sealed class AnalysisEngine
{
    private readonly TranscriptLoader _loader = new();

    public string ClaudeDirectory { get; }
    public AppSettings Settings { get; }
    public CostEstimator Cost { get; }

    public AnalysisEngine(AppSettings? settings = null)
    {
        Settings = settings ?? AppSettings.Load();
        ClaudeDirectory = string.IsNullOrWhiteSpace(Settings.ClaudeDirectoryOverride)
            ? TranscriptLoader.DefaultClaudeDirectory
            : Settings.ClaudeDirectoryOverride;
        Cost = CostEstimator.LoadWithOverride(Settings.PricingOverridePath);
    }

    public UsageSnapshot Analyze(DateTimeOffset? now = null)
    {
        now ??= DateTimeOffset.Now;
        var records = _loader.LoadAll(ClaudeDirectory);
        var home = Path.GetDirectoryName(ClaudeDirectory.TrimEnd(Path.DirectorySeparatorChar))
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (userTier, orgTier) = Aggregator.ReadRateLimitTiers(home);
        return Aggregator.Build(records, now.Value, Cost, userTier, orgTier);
    }

    public UsagePressure Pressure(UsageSnapshot snapshot) =>
        UsagePressure.Evaluate(snapshot.FiveHourWindow, snapshot.SevenDayWindow, Settings.FiveHourTokenBudget, Settings.WeeklyTokenBudget);
}
