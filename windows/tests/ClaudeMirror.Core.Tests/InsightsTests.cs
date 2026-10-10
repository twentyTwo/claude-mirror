using System.Text.Json;
using Xunit;

namespace ClaudeMirror.Core.Tests;

public class InsightsEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly CostEstimator Cost = CostEstimator.LoadDefault();

    private static UsageRecord Turn(DateTimeOffset at, string model = "claude-sonnet-5", string session = "s1",
        long input = 1_000, long output = 1_000, long cacheWrite = 0, long cacheRead = 0) =>
        new(at, session, Guid.NewGuid().ToString(), @"d:\work\app", "d--work-app", model, input, output, cacheWrite, cacheRead);

    private static UsageSnapshot Snapshot(IReadOnlyList<UsageRecord> records, RateLimitInfo? limits = null) =>
        Aggregator.Build(records, Now, Cost, rateLimits: limits, timeZone: TimeZoneInfo.Utc);

    private static RateLimitInfo Weekly(int percent, TimeSpan untilReset) =>
        new(Now, null, new RateLimitWindow(percent, Now + untilReset, null, null, null, null), Array.Empty<RateLimitEntry>());

    [Fact]
    public void NoRecentActivityYieldsSingleInfo()
    {
        var insights = InsightsEngine.Analyze(Snapshot(new[] { Turn(Now.AddDays(-60)) }), Cost, SubscriptionPlan.Pro);

        var only = Assert.Single(insights);
        Assert.Equal(InsightImpact.Info, only.Impact);
    }

    [Fact]
    public void OpusHeavyUsageSuggestsSonnetWithSavings()
    {
        var records = Enumerable.Range(0, 20)
            .Select(i => Turn(Now.AddHours(-i), "claude-opus-5", input: 100_000, output: 50_000))
            .ToList();

        var insight = Assert.Single(InsightsEngine.Analyze(Snapshot(records), Cost, SubscriptionPlan.Max20x), i => i.Title.StartsWith("Opus"));

        Assert.Equal(InsightImpact.High, insight.Impact);
        Assert.Equal(3, insight.Evidence.Count);
        Assert.Contains(insight.Actions, a => a.Contains("/model sonnet"));
        // Sonnet is 1/5 of Opus in the bundled table → 80% savings.
        var opusCost = records.Sum(r => Cost.EstimateCost(r)!.Value);
        Assert.Equal(opusCost * 0.8, insight.SavingsUsd!.Value, precision: 6);
    }

    [Fact]
    public void WeeklyPaceAheadOfScheduleWarns()
    {
        // 80% used with half the week left → projected 160%.
        var insights = InsightsEngine.Analyze(Snapshot(new[] { Turn(Now.AddHours(-1)) }, Weekly(80, TimeSpan.FromDays(3.5))), Cost, SubscriptionPlan.Pro);

        var pace = Assert.Single(insights, i => i.Title.StartsWith("On pace to hit the weekly limit"));
        Assert.Equal(InsightImpact.High, pace.Impact);
    }

    [Fact]
    public void UnusedWeeklyCapacityNearResetIsAnOpportunity()
    {
        var insights = InsightsEngine.Analyze(Snapshot(new[] { Turn(Now.AddHours(-1)) }, Weekly(20, TimeSpan.FromDays(1))), Cost, SubscriptionPlan.Pro);

        var tip = Assert.Single(insights, i => i.Title.Contains("of this week's capacity expires"));
        Assert.Equal("Utilization", tip.Category);
        Assert.StartsWith("80%", tip.Title);
        Assert.NotEmpty(tip.Actions);
        Assert.NotNull(tip.Expected);
    }

    [Fact]
    public void ColdCacheRebuildsAfterLongPausesAreCounted()
    {
        var records = new List<UsageRecord>();
        for (var i = 0; i < 4; i++)
        {
            var start = Now.AddDays(-i - 1);
            records.Add(Turn(start, session: $"s{i}", cacheRead: 100_000));
            records.Add(Turn(start.AddHours(2), session: $"s{i}", cacheWrite: 500_000)); // after the cache expired
        }

        var tip = Assert.Single(InsightsEngine.Analyze(Snapshot(records), Cost, SubscriptionPlan.Pro), i => i.Title.Contains("cold cache rebuilds"));

        Assert.StartsWith("4 ", tip.Title);
        // Premium over a warm read: 2M tokens × (3.75 − 0.3) $/M on Sonnet.
        Assert.Equal(2 * 3.45, tip.SavingsUsd!.Value, precision: 6);
    }

    [Fact]
    public void LargeContextShareIsFlagged()
    {
        var records = Enumerable.Range(0, 10).Select(i => Turn(Now.AddHours(-i), cacheRead: 300_000)).ToList();

        Assert.Contains(InsightsEngine.Analyze(Snapshot(records), Cost, SubscriptionPlan.Pro), i => i.Title.Contains("150K+ context"));
    }

    [Fact]
    public void LowUsageOnMaxSuggestsSmallerPlan()
    {
        // ~$0.018/turn on Sonnet, tiny compared to $200/month.
        var records = Enumerable.Range(0, 30).Select(i => Turn(Now.AddDays(-i))).ToList();

        var tip = Assert.Single(InsightsEngine.Analyze(Snapshot(records), Cost, SubscriptionPlan.Max20x), i => i.Title.Contains("over-provisioned"));
        Assert.Contains(tip.Actions, a => a.Contains("Max 5x"));
        Assert.Equal("Save $100/month.", tip.Expected);
    }

    [Fact]
    public void ResultsAreOrderedByImpact()
    {
        var records = Enumerable.Range(0, 20)
            .Select(i => Turn(Now.AddHours(-i), "claude-opus-5", input: 100_000, output: 50_000, cacheRead: 300_000))
            .ToList();

        var impacts = InsightsEngine.Analyze(Snapshot(records), Cost, SubscriptionPlan.Unknown).Select(i => (int)i.Impact).ToList();
        Assert.Equal(impacts.OrderByDescending(x => x), impacts);
    }
}

public class UsageProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly CostEstimator Cost = CostEstimator.LoadDefault();

    // 1M input tokens on Sonnet = $3.
    private static UsageRecord Turn(DateTimeOffset at, string session = "s1") =>
        new(at, session, Guid.NewGuid().ToString(), @"d:\work\app", "d--work-app", "claude-sonnet-5", 1_000_000, 0, 0, 0);

    private static RateLimitInfo Limits(int weekly, DateTimeOffset weeklyReset, int? fiveHour = null, DateTimeOffset? fiveReset = null) =>
        new(Now,
            fiveHour is null ? null : new RateLimitWindow(fiveHour, fiveReset, null, null, null, null),
            new RateLimitWindow(weekly, weeklyReset, null, null, null, null),
            Array.Empty<RateLimitEntry>());

    [Fact]
    public void PastWeeksAreCalibratedAgainstCurrentPercent()
    {
        // Current week (started 2 days ago): $6 = 20% → $0.30 per percent. Previous week: $15 → 50%.
        var reset = Now.AddDays(5);
        var records = new List<UsageRecord> { Turn(Now.AddDays(-1)), Turn(Now.AddDays(-1.5)) };
        records.AddRange(Enumerable.Range(0, 5).Select(i => Turn(Now.AddDays(-3 - i * 0.5))));
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(20, reset));

        var p = UsageProfile.Build(snapshot, Cost);

        var past = Assert.Single(p.CompletedWeeks);
        Assert.Equal(50, past.EstimatedPercent!.Value, precision: 6);
        Assert.Equal(20, p.CurrentWeek!.EstimatedPercent);
    }

    [Fact]
    public void FiveHourBlocksStartAtFirstMessageAfterExpiry()
    {
        var records = new[]
        {
            Turn(Now.AddHours(-20)), Turn(Now.AddHours(-17)),   // block 1 (within 5h of -20)
            Turn(Now.AddHours(-14)),                              // block 2
            Turn(Now.AddHours(-1)),                               // block 3 = current
        };
        // Current window: $3 = 30% → $0.10 per percent, so block 1 ($6) ≈ 60%.
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(10, Now.AddDays(3), 30, Now.AddHours(4)));

        var p = UsageProfile.Build(snapshot, Cost);

        Assert.True(p.FiveHourCalibrated);
        Assert.Equal(3, p.FiveHourBlocks.Count);
        Assert.Equal(2, p.FiveHourBlocks[0].Turns);
        Assert.Equal(60, p.FiveHourBlocks[0].EstimatedPercent!.Value, precision: 6);
    }

    [Fact]
    public void LowWeeklyHistoryProducesUtilizationCardWithActions()
    {
        var reset = Now.AddDays(5);
        var records = new List<UsageRecord> { Turn(Now.AddDays(-1)), Turn(Now.AddDays(-1.5)) }; // $6 = 20%
        records.Add(Turn(Now.AddDays(-4)));                                                       // $3 → 10%
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(20, reset));

        var tip = Assert.Single(InsightsEngine.Analyze(snapshot, Cost, SubscriptionPlan.Max5x), i => i.Title.StartsWith("You use about"));

        Assert.Equal(InsightImpact.High, tip.Impact);
        Assert.Contains(tip.Evidence, e => e.Contains("10%"));
        Assert.True(tip.Actions.Count >= 3);
        Assert.Contains("8×", tip.Expected);
    }

    [Fact]
    public void HittingFiveHourLimitIsReported()
    {
        var records = new List<UsageRecord>();
        for (var d = 1; d <= 3; d++)
            records.AddRange(Enumerable.Range(0, 10).Select(i => Turn(Now.AddDays(-d).AddMinutes(i * 10), $"s{d}"))); // $30 per window
        records.Add(Turn(Now.AddHours(-1)));
        // Current window $3 = 10% → $0.30 per percent → each past window ≈ 100%.
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(30, Now.AddDays(3), 10, Now.AddHours(4)));

        var tip = Assert.Single(InsightsEngine.Analyze(snapshot, Cost, SubscriptionPlan.Pro), i => i.Title.StartsWith("You hit the 5-hour limit"));
        Assert.Equal(InsightImpact.High, tip.Impact);
        Assert.Contains(tip.Evidence, e => e.Contains("90%+"));
    }
}

public class ClaudeInsightsClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParsesStructuredOutput()
    {
        const string stdout = """
            {"type":"result","is_error":false,"total_cost_usd":0.05,"result":"ignored",
             "structured_output":{"summary":"Mostly Opus.","tips":[
               {"title":"Use Sonnet","why":"Cheaper.","evidence":["96% Opus"],"actions":["/model sonnet","Opus for planning"],"expected":"Half the usage","category":"Cost","impact":"high"},
               {"title":"","detail":"skipped: no title","category":"Cost","impact":"low"},
               {"title":"Clear more","detail":"Smaller context.","category":"Habits","impact":"Medium"}]}}
            """;

        var r = ClaudeInsightsClient.ParseCliOutput(stdout, "sonnet", Now);

        Assert.Equal("Mostly Opus.", r.Summary);
        Assert.Equal(0.05, r.CostUsd);
        Assert.Equal(2, r.Tips.Count);
        Assert.Equal(InsightImpact.High, r.Tips[0].Impact);
        Assert.Equal("Cheaper.", r.Tips[0].Detail);
        Assert.Equal(["96% Opus"], r.Tips[0].Evidence);
        Assert.Equal(2, r.Tips[0].Actions.Count);
        Assert.Equal("Half the usage", r.Tips[0].Expected);
        Assert.Equal(InsightImpact.Medium, r.Tips[1].Impact);
        Assert.Empty(r.Tips[1].Actions);
        Assert.Equal("Habits", r.Tips[1].Category);
    }

    [Fact]
    public void ParsesTipChartsAndDropsMalformedOnes()
    {
        const string stdout = """
            {"type":"result","is_error":false,"structured_output":{"summary":"S","tips":[
               {"title":"Fill the week","why":"W","evidence":[],"actions":[],"expected":"E","category":"Utilization","impact":"high",
                "chart":{"title":"Weekly use","unit":"%","labels":["Sep 11","Sep 18","Now"],"values":[99.3,47.9,44],"target":80}},
               {"title":"Mismatched","why":"W","evidence":[],"actions":[],"expected":"E","category":"Habits","impact":"low",
                "chart":{"title":"Bad","unit":"%","labels":["a","b"],"values":[1]}}]}}
            """;

        var r = ClaudeInsightsClient.ParseCliOutput(stdout, "sonnet", Now);

        var chart = r.Tips[0].Chart!;
        Assert.Equal("Weekly use", chart.Title);
        Assert.Equal(["Sep 11", "Sep 18", "Now"], chart.Labels);
        Assert.Equal([99.3, 47.9, 44], chart.Values);
        Assert.Equal(80, chart.Target);
        Assert.Null(r.Tips[1].Chart);
    }

    [Theory]
    [InlineData(new[] { "Sep 4", "Sep 11", "Sep 18", "Oct 2" }, new[] { 7.0, 119, 78, 71 }, "%", TipChartKind.Line)]
    [InlineData(new[] { "06", "07", "08", "09" }, new[] { 39.0, 60, 125, 292 }, "turns", TipChartKind.Line)]
    [InlineData(new[] { "Mon", "Tue", "Wed", "Thu" }, new[] { 9.0, 9, 1, 21 }, "%", TipChartKind.Column)]
    [InlineData(new[] { "bounce-town", "bolo", "run-amok" }, new[] { 222_000.0, 131_000, 396_000 }, "tok", TipChartKind.Bars)]
    [InlineData(new[] { "Opus", "Sonnet", "Haiku" }, new[] { 70.0, 25, 5 }, "%", TipChartKind.Donut)]
    public void InfersChartKindFromTheData(string[] labels, double[] values, string unit, TipChartKind expected)
    {
        Assert.Equal(expected, TipCharts.Resolve(new TipChart("t", unit, labels, values)));
    }

    [Fact]
    public void ChartKindFromClaudeIsKeptOnlyWhenTheDataFits()
    {
        var shares = new TipChart("t", "%", ["a", "b"], [60, 40]);
        Assert.Equal(TipChartKind.Bars, TipCharts.Resolve(shares with { Kind = TipChartKind.Bars }));
        // A line needs at least three points; a meter exactly one value.
        Assert.NotEqual(TipChartKind.Line, TipCharts.Resolve(shares with { Kind = TipChartKind.Line }));
        Assert.Equal(TipChartKind.Meter, TipCharts.Resolve(new TipChart("t", "%", ["This week"], [71], 100)));
    }

    [Fact]
    public void ParsesMeterChartAndRejectsLoneValueWithoutTarget()
    {
        const string stdout = """
            {"type":"result","is_error":false,"structured_output":{"summary":"S","tips":[
               {"title":"A","why":"W","evidence":[],"actions":[],"expected":"E","category":"Utilization","impact":"high",
                "chart":{"kind":"meter","title":"This week","unit":"%","labels":["Used"],"values":[71],"target":100}},
               {"title":"B","why":"W","evidence":[],"actions":[],"expected":"E","category":"Habits","impact":"low",
                "chart":{"kind":"meter","title":"Lone","unit":"%","labels":["Used"],"values":[71]}}]}}
            """;

        var r = ClaudeInsightsClient.ParseCliOutput(stdout, "sonnet", Now);

        Assert.Equal(TipChartKind.Meter, r.Tips[0].Chart!.Kind);
        Assert.Null(r.Tips[1].Chart);
    }

    [Fact]
    public void FallsBackToJsonInsideResult()
    {
        var inner = JsonSerializer.Serialize(new { summary = "S", tips = new[] { new { title = "T", detail = "D", category = "Cost", impact = "low" } } });
        var stdout = JsonSerializer.Serialize(new { type = "result", is_error = false, result = inner });

        var r = ClaudeInsightsClient.ParseCliOutput(stdout, "haiku", Now);

        Assert.Equal("S", r.Summary);
        Assert.Equal(InsightImpact.Low, Assert.Single(r.Tips).Impact);
    }

    [Fact]
    public void PlainTextResultBecomesSummary()
    {
        var r = ClaudeInsightsClient.ParseCliOutput("""{"type":"result","is_error":false,"result":"Just text."}""", "sonnet", Now);

        Assert.Equal("Just text.", r.Summary);
        Assert.Empty(r.Tips);
    }

    [Theory]
    [InlineData("""{"type":"result","is_error":true,"result":"Not logged in"}""", "Not logged in")]
    [InlineData("not json at all", "Unexpected output")]
    public void ErrorsBecomeInvalidOperation(string stdout, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ClaudeInsightsClient.ParseCliOutput(stdout, "sonnet", Now));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void SummaryContainsAggregatesButNoTranscriptContent()
    {
        var cost = CostEstimator.LoadDefault();
        var records = new[]
        {
            new UsageRecord(Now.AddHours(-2), "s1", "u1", @"d:\work\app", "d--work-app", "claude-opus-5", 10, 20, 30, 40),
            new UsageRecord(Now.AddHours(-1), "s1", "u2", @"d:\work\app", "d--work-app", "claude-sonnet-5", 1, 2, 3, 4),
        };
        var snapshot = Aggregator.Build(records, Now, cost);

        var json = ClaudeInsightsClient.BuildUsageSummary(snapshot, cost, SubscriptionPlan.Max5x, new[] { new Insight("Cost", "Rule title", "d", InsightImpact.Low) });

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("Max 5x", root.GetProperty("plan").GetString());
        Assert.Equal(2, root.GetProperty("last30Days").GetProperty("turns").GetInt32());
        Assert.Equal(24, root.GetProperty("rhythm").GetProperty("turnsByLocalHour").GetArrayLength());
        Assert.Equal(1, root.GetProperty("fiveHourWindowsLast30Days").GetArrayLength());
        Assert.Equal(2, root.GetProperty("models").GetArrayLength());
        Assert.Equal("app", root.GetProperty("projects")[0].GetProperty("name").GetString());
        Assert.Equal("Rule title", root.GetProperty("ruleFindings")[0].GetString());
    }

    [Fact]
    public void CachedResultRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var result = new AiInsightsResult(Now, "sonnet", "S", new[] { new Insight("Cost", "T", "D", InsightImpact.High) { Actions = ["a1"] } }, 0.1);
            ClaudeInsightsClient.SaveCached(result, path);

            var loaded = ClaudeInsightsClient.LoadCached(path)!;
            Assert.Equal("S", loaded.Summary);
            var tip = Assert.Single(loaded.Tips);
            Assert.Equal(InsightImpact.High, tip.Impact);
            Assert.Equal(["a1"], tip.Actions);
            Assert.Null(ClaudeInsightsClient.LoadCached(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(-1, 5, false)]    // generated yesterday, week started 2 days ago
    [InlineData(-3, 5, true)]     // generated before this week started
    [InlineData(-3, null, false)] // no limit data: under a week old
    [InlineData(-8, null, true)]  // no limit data: over a week old
    [InlineData(-3, -1, true)]    // reset time already passed (old limit data): the week started then
    [InlineData(0, -1, false)]
    [InlineData(-3, -9, true)]    // reset passed 9 days ago: rolled forward, the week started 2 days ago
    [InlineData(-1, -9, false)]
    public void TipsGoStaleWhenTheWeekResets(int generatedDaysAgo, int? resetInDays, bool stale)
    {
        var result = new AiInsightsResult(Now.AddDays(generatedDaysAgo), "sonnet", "S", Array.Empty<Insight>(), null);

        Assert.Equal(stale, result.IsStale(Now, resetInDays is { } d ? Now.AddDays(d) : null));
    }
}
