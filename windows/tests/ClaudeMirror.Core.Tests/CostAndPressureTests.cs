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
        Assert.Null(p.FiveHourResetsAt);
        Assert.Null(p.WeeklyResetsAt);
    }

    [Fact]
    public void RateLimitsCarryResetTimes()
    {
        var five = new DateTimeOffset(2026, 11, 20, 3, 30, 0, TimeSpan.Zero);
        var week = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var info = new RateLimitInfo(DateTimeOffset.UtcNow,
            new RateLimitWindow(17, five, null, null, null, null),
            new RateLimitWindow(75, week, null, null, null, null),
            Array.Empty<RateLimitEntry>());

        var p = UsagePressure.FromRateLimits(info);

        Assert.Equal(five, p.FiveHourResetsAt);
        Assert.Equal(week, p.WeeklyResetsAt);
    }

    private static UsagePressure Pressure(int fivePct, DateTimeOffset fiveReset, int weekPct, DateTimeOffset weekReset, string severity = "normal") =>
        UsagePressure.FromRateLimits(new RateLimitInfo(DateTimeOffset.UtcNow,
            new RateLimitWindow(fivePct, fiveReset, null, null, null, null),
            new RateLimitWindow(weekPct, weekReset, null, null, null, null),
            new[] { new RateLimitEntry("session", "session", fivePct, severity, fiveReset, IsActive: true) }));

    [Fact]
    public void AsOfBeforeAnyResetIsUnchanged()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var p = Pressure(95, now.AddMinutes(1), 40, now.AddDays(2), severity: "critical");

        Assert.Same(p, p.AsOf(now));
    }

    [Fact]
    public void AsOfAfterFiveHourResetDropsItToZero()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var weekReset = now.AddDays(2);
        var p = Pressure(95, now.AddSeconds(-10), 40, weekReset).AsOf(now);

        Assert.Equal(0, p.FiveHourFraction);
        Assert.Null(p.FiveHourResetsAt);
        Assert.Equal(0.40, p.WeeklyFraction!.Value, precision: 9);
        Assert.Equal(weekReset, p.WeeklyResetsAt);
        Assert.Equal(UsagePressureState.Ok, p.State);
    }

    [Fact]
    public void AsOfAfterWeeklyResetRollsToNextWeek()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var weekReset = now.AddMinutes(-5);
        var p = Pressure(10, now.AddHours(3), 99, weekReset).AsOf(now);

        Assert.Equal(0, p.WeeklyFraction);
        Assert.Equal(weekReset.AddDays(7), p.WeeklyResetsAt);
        Assert.Equal(0.10, p.FiveHourFraction!.Value, precision: 9);
    }
}

public class TimeLeftFormattingTests
{
    [Theory]
    [InlineData(0, "<1m")]
    [InlineData(-120, "<1m")]
    [InlineData(59, "<1m")]
    [InlineData(45 * 60 + 59, "45m")]
    [InlineData(2 * 3600 + 5 * 60 + 30, "2h 05m")]
    [InlineData(23 * 3600 + 59 * 60, "23h 59m")]
    [InlineData(3 * 86400 + 4 * 3600 + 59 * 60, "3d 4h")]
    public void CompactTimeLeft(int seconds, string expected) =>
        Assert.Equal(expected, Formatting.TimeLeft(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void UnknownResetHasNoTimeLeft() =>
        Assert.Null(Formatting.TimeLeft(null, DateTimeOffset.Now));

    [Fact]
    public void ResetClockNamesTheDayOnlyWhenNotToday()
    {
        var now = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 20)));
        Assert.Equal("17:45", Formatting.ResetClock(now.AddHours(8).AddMinutes(45), now));
        Assert.Equal("Mon 09:00", Formatting.ResetClock(now.AddDays(3), now));
    }
}
