using System.Text.Json;
using Xunit;

namespace ClaudeLens.Core.Tests;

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

        var tip = Assert.Single(insights, i => i.Title.Contains("still unused"));
        Assert.Equal("Utilization", tip.Category);
        Assert.Contains("80%", tip.Title);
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
        Assert.Contains("Max 5x", tip.Detail);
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

public class ClaudeInsightsClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParsesStructuredOutput()
    {
        const string stdout = """
            {"type":"result","is_error":false,"total_cost_usd":0.05,"result":"ignored",
             "structured_output":{"summary":"Mostly Opus.","tips":[
               {"title":"Use Sonnet","detail":"Cheaper.","category":"Cost","impact":"high"},
               {"title":"","detail":"skipped: no title","category":"Cost","impact":"low"},
               {"title":"Clear more","detail":"Smaller context.","category":"Habits","impact":"Medium"}]}}
            """;

        var r = ClaudeInsightsClient.ParseCliOutput(stdout, "sonnet", Now);

        Assert.Equal("Mostly Opus.", r.Summary);
        Assert.Equal(0.05, r.CostUsd);
        Assert.Equal(2, r.Tips.Count);
        Assert.Equal(InsightImpact.High, r.Tips[0].Impact);
        Assert.Equal(InsightImpact.Medium, r.Tips[1].Impact);
        Assert.Equal("Habits", r.Tips[1].Category);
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
        Assert.Equal(2, root.GetProperty("models").GetArrayLength());
        Assert.Equal("app", root.GetProperty("projects")[0].GetProperty("name").GetString());
        Assert.Equal(24, root.GetProperty("turnsByLocalHour").GetArrayLength());
        Assert.Equal("Rule title", root.GetProperty("ruleFindings")[0].GetString());
    }

    [Fact]
    public void CachedResultRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), "claudelens-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var result = new AiInsightsResult(Now, "sonnet", "S", new[] { new Insight("Cost", "T", "D", InsightImpact.High) }, 0.1);
            ClaudeInsightsClient.SaveCached(result, path);

            var loaded = ClaudeInsightsClient.LoadCached(path)!;
            Assert.Equal("S", loaded.Summary);
            Assert.Equal(InsightImpact.High, Assert.Single(loaded.Tips).Impact);
            Assert.Null(ClaudeInsightsClient.LoadCached(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
