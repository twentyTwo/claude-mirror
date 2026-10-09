using Xunit;

namespace ClaudeMirror.Core.Tests;

public class CoachEngineTests
{
    // Local time so weekday/hour bucketing (which uses local time) is machine-independent. A Sunday.
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Local));
    private static readonly CostEstimator Cost = CostEstimator.LoadDefault();

    private static UsageRecord Turn(DateTimeOffset at, string session = "s1", long context = 1_000, long output = 1_000) =>
        new(at, session, Guid.NewGuid().ToString(), @"d:\work\app", "d--work-app", "claude-sonnet-5", 0, output, 0, context);

    private static RateLimitInfo Weekly(int percent, TimeSpan untilReset) =>
        new(Now, null, new RateLimitWindow(percent, Now + untilReset, null, null, null, null), Array.Empty<RateLimitEntry>());

    private static CoachReport Coach(IReadOnlyList<UsageRecord> records, RateLimitInfo? limits = null) =>
        CoachEngine.Build(UsageProfile.Build(Aggregator.Build(records, Now, Cost, rateLimits: limits), Cost), Cost);

    [Fact]
    public void NoLimitDataMeansNoHeadroom()
    {
        Assert.Null(Coach(new[] { Turn(Now.AddHours(-1)) }).Headroom);
    }

    [Fact]
    public void LightWeekShowsRoomWithDailyAllowance()
    {
        // 20% used, 3.5 days left → ~23% a day available.
        var h = Coach(new[] { Turn(Now.AddHours(-1)) }, Weekly(20, TimeSpan.FromDays(3.5))).Headroom!;

        Assert.Equal(HeadroomStatus.Room, h.Status);
        Assert.Equal("80% of this week is still free", h.Headline);
        Assert.Equal(80 / 3.5, h.PerDayToFill, precision: 6);
    }

    [Fact]
    public void FastWeekIsFlaggedAsOverpacing()
    {
        var h = Coach(new[] { Turn(Now.AddHours(-1)) }, Weekly(80, TimeSpan.FromDays(3.5))).Headroom!;

        Assert.Equal(HeadroomStatus.Overpacing, h.Status);
        Assert.Equal(160, h.ProjectedPercent!.Value, precision: 6);
    }

    [Fact]
    public void LastDayWithCapacityLeftSaysToQueueWorkNow()
    {
        var h = Coach(new[] { Turn(Now.AddHours(-1)) }, Weekly(30, TimeSpan.FromHours(6))).Headroom!;

        Assert.Equal(HeadroomStatus.Room, h.Status);
        Assert.Contains("Queue backlog work now", h.Guidance);
        Assert.Equal(70, h.PerDayToFill, precision: 6); // never more than what's left
    }

    [Fact]
    public void QuietHoursFindTheLongestIdleStretchAcrossMidnight()
    {
        // Work only 09:00–17:59 every day for two weeks.
        var records = new List<UsageRecord>();
        for (int d = 1; d <= 14; d++)
            for (int h = 9; h < 18; h++)
                records.Add(Turn(new DateTimeOffset(Now.Date.AddDays(-d).AddHours(h))));

        var q = Coach(records).Quiet!;

        Assert.Equal(18, q.StartHour);
        Assert.Equal(15, q.Hours);
        Assert.Contains("3 free 5-hour windows", q.Headline);
    }

    [Fact]
    public void WeekdayRhythmFindsBusiestDay()
    {
        // Three weeks: one light turn every day, plus heavy work on Tuesdays.
        var records = new List<UsageRecord>();
        for (int d = 1; d <= 21; d++)
        {
            var day = new DateTimeOffset(Now.Date.AddDays(-d).AddHours(10));
            records.Add(Turn(day));
            if (day.DayOfWeek == DayOfWeek.Tuesday)
                records.Add(Turn(day.AddHours(1), output: 200_000));
        }

        var w = Coach(records).Weekdays!;

        Assert.Equal(1, w.Heaviest); // Monday-first index
        Assert.StartsWith("Tuesday is your busiest day", w.Headline);
        Assert.Equal(1.0, w.Days.Sum(x => x.Share), precision: 6);
    }

    [Fact]
    public void ContextGuideCountsTurnsUntilTheFreshLine()
    {
        // Sessions whose context grows by 25K per turn cross 100K on turn 4.
        var records = new List<UsageRecord>();
        for (int s = 0; s < 4; s++)
            for (int t = 1; t <= 8; t++)
                records.Add(Turn(Now.AddDays(-s - 1).AddMinutes(t), session: $"s{s}", context: 25_000L * t));

        var c = Coach(records).Context!;

        Assert.Equal(4, c.MedianTurnsToFresh);
        Assert.Equal(4, c.SessionsPastFresh);
        Assert.Equal(20, c.TurnsPastFresh);
        Assert.Contains("every 4 turns", c.Headline);
        Assert.Equal(25_000, c.Growth[0].Median);
        Assert.NotEmpty(c.Techniques);
    }
}
