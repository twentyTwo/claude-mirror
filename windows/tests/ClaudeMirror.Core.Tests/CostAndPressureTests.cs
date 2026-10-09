using Xunit;

namespace ClaudeMirror.Core.Tests;

public class CostEstimatorTests
{
    private static UsageRecord Record(string model, long input, long output, long cacheWrite, long cacheRead) =>
        new(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero), "s", "u", null, "f", model, input, output, cacheWrite, cacheRead);

    [Fact]
    public void EstimatesKnownModelAtPerMillionRates()
    {
        var cost = CostEstimator.LoadDefault();

        // 1M of each: 15 + 75 + 18.75 + 1.875 = 110.625 USD.
        var r = Record("claude-opus-5", 1_000_000, 1_000_000, 1_000_000, 1_000_000);
        Assert.Equal(110.625, cost.EstimateCost(r)!.Value, precision: 9);
    }

    [Fact]
    public void UnknownModelHasNoEstimate()
    {
        var cost = CostEstimator.LoadDefault();

        Assert.False(cost.KnowsModel("gpt-nope"));
        Assert.Null(cost.EstimateCost(Record("gpt-nope", 1, 2, 3, 4)));
    }

    [Fact]
    public void PrefixMatchingPrefersLongestMatch()
    {
        var cost = CostEstimator.LoadDefault();

        // 'claude-opus' family matched by prefix regardless of suffix.
        Assert.True(cost.KnowsModel("claude-opus-4-5-20260101"));
    }

    [Fact]
    public void OverrideFileReplacesBundledTable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pricingPath = Path.Combine(dir, "pricing.json");
            File.WriteAllText(pricingPath, """
                {"models":[{"prefix":"claude-opus","input":1,"output":1,"cacheRead":1,"cacheWrite":1}]}
                """);

            var cost = CostEstimator.LoadWithOverride(pricingPath);
            var r = Record("claude-opus-5", 1_000_000, 0, 0, 0);
            Assert.Equal(1.0, cost.EstimateCost(r)!.Value, precision: 9);
            Assert.False(cost.KnowsModel("claude-sonnet-5"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class UsagePressureTests
{
    private static WindowUsage Window(long total) =>
        new("w", DateTimeOffset.MinValue, new UsageTotals(total, 0, 0, 0), 0, false);

    [Fact]
    public void NoBudgetsMeansUnknown()
    {
        var p = UsagePressure.Evaluate(Window(1_000), Window(1_000), 0, 0);
        Assert.Equal(UsagePressureState.Unknown, p.State);
        Assert.Null(p.FiveHourFraction);
        Assert.Null(p.WeeklyFraction);
    }

    [Theory]
    [InlineData(10, UsagePressureState.Ok)]
    [InlineData(70, UsagePressureState.Warning)]
    [InlineData(90, UsagePressureState.High)]
    public void WeeklyBudgetDrivesState(long usedPercent, UsagePressureState expected)
    {
        var p = UsagePressure.Evaluate(Window(0), Window(usedPercent * 100), 0, 10_000);
        Assert.Equal(expected, p.State);
    }

    [Fact]
    public void WorstWindowWinsAndClampsAtOne()
    {
        var p = UsagePressure.Evaluate(Window(150_000), Window(10), 100_000, 1_000);
        Assert.Equal(UsagePressureState.High, p.State);
        Assert.Equal(1.0, p.FiveHourFraction!.Value, precision: 9);
        Assert.Equal(0.01, p.WeeklyFraction!.Value, precision: 9);
    }
}
