namespace ClaudeMirror.Core;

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
        var rateLimits = RateLimitReader.Read(home);
        return Aggregator.Build(records, now.Value, Cost, userTier, orgTier, rateLimits: rateLimits, sessionTitles: _loader.SessionTitles);
    }

    /// <summary>Real cached limits when available; otherwise the user's token budgets.</summary>
    public UsagePressure Pressure(UsageSnapshot snapshot) =>
        snapshot.RateLimits is { } rl
            ? UsagePressure.FromRateLimits(rl)
            : UsagePressure.Evaluate(snapshot.FiveHourWindow, snapshot.SevenDayWindow, Settings.FiveHourTokenBudget, Settings.WeeklyTokenBudget);

    /// <summary>Fetches live limits from Anthropic's OAuth usage endpoint using Claude Code's credentials. Null on any failure.</summary>
    public Task<RateLimitInfo?> FetchLiveRateLimitsAsync(CancellationToken ct = default) =>
        new LiveRateLimitClient(ClaudeDirectory).FetchAsync(ct);
}
