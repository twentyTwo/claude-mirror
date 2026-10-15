namespace ClaudeMirror.Core;

/// <summary>Facade the UI calls: loads settings + transcripts and produces a snapshot with limit pressure.</summary>
public sealed class AnalysisEngine
{
    private readonly TranscriptLoader _loader = new();
    private readonly CalibrationStore _calibration;

    public string ClaudeDirectory { get; }
    public AppSettings Settings { get; }
    public CostEstimator Cost { get; }
    /// <summary>This device's Pro license; Free when there is none.</summary>
    public LicenseManager Licensing { get; }

    public AnalysisEngine(AppSettings? settings = null, CalibrationStore? calibration = null, LicenseManager? licensing = null)
    {
        _calibration = calibration ?? new CalibrationStore(CalibrationStore.DefaultPath);
        Settings = settings ?? AppSettings.Load();
        ClaudeDirectory = string.IsNullOrWhiteSpace(Settings.ClaudeDirectoryOverride)
            ? TranscriptLoader.DefaultClaudeDirectory
            : Settings.ClaudeDirectoryOverride;
        Cost = CostEstimator.LoadWithOverride(Settings.PricingOverridePath);
        Licensing = licensing ?? new LicenseManager();
    }

    public UsageSnapshot Analyze(DateTimeOffset? now = null)
    {
        now ??= DateTimeOffset.Now;
        var records = _loader.LoadAll(ClaudeDirectory);
        var home = Path.GetDirectoryName(ClaudeDirectory.TrimEnd(Path.DirectorySeparatorChar))
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (userTier, orgTier) = Aggregator.ReadRateLimitTiers(home);
        var rateLimits = RateLimitReader.Read(home);
        // Claude Code's cache is a real reading too, even when a live fetch replaces it for display.
        _calibration.Observe(rateLimits, records, r => Cost.EstimateCost(r) ?? 0);
        return Aggregator.Build(records, now.Value, Cost, userTier, orgTier, rateLimits: rateLimits, sessionTitles: _loader.SessionTitles);
    }

    /// <summary>Usage profile whose estimates are calibrated on every limit reading seen so far, including this snapshot's.</summary>
    public UsageProfile Profile(UsageSnapshot snapshot)
    {
        _calibration.Observe(snapshot.RateLimits, snapshot.Records, r => Cost.EstimateCost(r) ?? 0);
        return UsageProfile.Build(snapshot, Cost, _calibration.Best(snapshot.AsOf));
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
