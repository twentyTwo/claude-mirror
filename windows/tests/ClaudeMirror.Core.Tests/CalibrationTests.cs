using Xunit;

namespace ClaudeMirror.Core.Tests;

public class CalibrationTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly CostEstimator Cost = CostEstimator.LoadDefault();
    private static double Usd(UsageRecord r) => Cost.EstimateCost(r) ?? 0;

    // 1M input tokens on Sonnet = $3.
    private static UsageRecord Turn(DateTimeOffset at) =>
        new(at, "s1", Guid.NewGuid().ToString(), @"d:\work\app", "d--work-app", "claude-sonnet-5", 1_000_000, 0, 0, 0);

    private static RateLimitInfo Limits(DateTimeOffset fetchedAt, int weekly, DateTimeOffset weeklyReset, int? fiveHour = null, DateTimeOffset? fiveReset = null) =>
        new(fetchedAt,
            fiveHour is null ? null : new RateLimitWindow(fiveHour, fiveReset, null, null, null, null),
            new RateLimitWindow(weekly, weeklyReset, null, null, null, null),
            Array.Empty<RateLimitEntry>());

    [Fact]
    public void ReadingsBelowTheMinimumAreIgnored()
    {
        var store = new CalibrationStore();
        store.Observe(Limits(Now, 2, Now.AddDays(6)), [Turn(Now.AddHours(-1))], Usd);

        Assert.Empty(store.Samples);
        Assert.Null(store.Best(Now).WeeklyDollarsPerPercent);
    }

    [Fact]
    public void CostIsCountedOnlyUpToWhenTheReadingWasFetched()
    {
        var store = new CalibrationStore();
        var records = new[] { Turn(Now.AddHours(-3)), Turn(Now.AddHours(-1)) };
        store.Observe(Limits(Now.AddHours(-2), 10, Now.AddDays(6)), records, Usd);

        Assert.Equal(0.30, store.Best(Now).WeeklyDollarsPerPercent!.Value, precision: 6); // $3 = 10%
    }

    [Fact]
    public void AWindowKeepsItsHighestPercentReading()
    {
        var store = new CalibrationStore();
        var reset = Now.AddDays(6);
        var records = new[] { Turn(Now.AddHours(-3)), Turn(Now.AddHours(-1)) };
        store.Observe(Limits(Now.AddHours(-2), 10, reset), records, Usd);
        store.Observe(Limits(Now, 30, reset), records, Usd);
        store.Observe(Limits(Now, 20, reset), records, Usd); // stale lower reading

        var sample = Assert.Single(store.Samples);
        Assert.Equal(30, sample.Percent);
        Assert.Equal(6, sample.CostUsd, precision: 6);
    }

    [Fact]
    public void BestIsTheLeastContaminatedRecentReading()
    {
        var store = new CalibrationStore();
        // Last week: $9 = 30% → $0.30. This week: $3 = 50% (mostly claude.ai chats) → $0.06.
        var records = new[] { Turn(Now.AddDays(-8)), Turn(Now.AddDays(-7.5)), Turn(Now.AddDays(-7.2)), Turn(Now.AddHours(-1)) };
        store.Observe(Limits(Now.AddDays(-7.1), 30, Now.AddDays(-7)), records, Usd);
        store.Observe(Limits(Now, 50, Now.AddDays(7)), records, Usd);

        Assert.Equal(0.30, store.Best(Now).WeeklyDollarsPerPercent!.Value, precision: 6);
        Assert.Null(store.Best(Now.AddDays(60)).WeeklyDollarsPerPercent); // both too old by then
    }

    [Fact]
    public void SamplesSurviveAReload()
    {
        var path = Path.Combine(Path.GetTempPath(), $"calibration-{Guid.NewGuid():N}.json");
        try
        {
            new CalibrationStore(path).Observe(Limits(Now, 10, Now.AddDays(6), 20, Now.AddHours(4)), [Turn(Now.AddHours(-1))], Usd);

            var best = new CalibrationStore(path).Best(Now);
            Assert.Equal(0.30, best.WeeklyDollarsPerPercent!.Value, precision: 6);
            Assert.Equal(0.15, best.FiveHourDollarsPerPercent!.Value, precision: 6);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RememberedCalibrationEstimatesWeeksRightAfterAReset()
    {
        // The week reset an hour ago and reads 1%: nothing to scale from without the remembered $0.30 per percent.
        var records = new[] { Turn(Now.AddDays(-3)), Turn(Now.AddDays(-2)), Turn(Now.AddMinutes(-30)) };
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(Now, 1, Now.AddDays(7).AddHours(-1)));

        Assert.Empty(UsageProfile.Build(snapshot, Cost).CompletedWeeks);

        var p = UsageProfile.Build(snapshot, Cost, new Calibration(0.30, null));
        Assert.Equal(20, Assert.Single(p.CompletedWeeks).EstimatedPercent!.Value, precision: 6);
        Assert.Equal(1, p.CurrentWeek!.EstimatedPercent);
    }

    [Fact]
    public void WindowEstimatesAreCappedAndTheOpenWindowShowsItsRealPercent()
    {
        var records = new[]
        {
            Turn(Now.AddHours(-20)), Turn(Now.AddHours(-19)), // $6 at $0.05 per percent would be 120%
            Turn(Now.AddHours(-1)),                            // open window
        };
        var snapshot = Aggregator.Build(records, Now, Cost, rateLimits: Limits(Now, 10, Now.AddDays(3), 4, Now.AddHours(4)));

        var p = UsageProfile.Build(snapshot, Cost, new Calibration(null, 0.05));

        Assert.Equal(100, p.FiveHourBlocks[0].EstimatedPercent);
        Assert.Equal(4, p.FiveHourBlocks[1].EstimatedPercent);
    }
}
