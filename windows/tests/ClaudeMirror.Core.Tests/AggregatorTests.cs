using Xunit;

namespace ClaudeMirror.Core.Tests;

public class AggregatorTests : FixtureBase
{
    private static readonly DateTimeOffset Now = new(2026, 9, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private UsageSnapshot BuildSnapshot() =>
        Aggregator.Build(new TranscriptLoader().LoadAll(FixtureClaudeRoot), Now, CostEstimator.LoadDefault(), timeZone: Utc);

    [Fact]
    public void GrandTotalsMatchFixtures()
    {
        var s = BuildSnapshot();

        Assert.Equal(26_210, s.GrandTotal.Input);
        Assert.Equal(10_040, s.GrandTotal.Output);
        Assert.Equal(8_220, s.GrandTotal.CacheCreation);
        Assert.Equal(55_330, s.GrandTotal.CacheRead);
        Assert.Equal(99_800, s.GrandTotal.Total);
    }

    [Fact]
    public void CostIsEstimatedAndUnknownModelIsFlagged()
    {
        var s = BuildSnapshot();

        // 0.0358125 + 0.0714 + 0.000714 + 0.45 + 0.02916 (claude-future-9 excluded).
        Assert.Equal(0.5870865, s.TotalEstimatedCostUsd, precision: 9);
        Assert.True(s.HasUnknownCost);
    }

    [Fact]
    public void GroupsByLocalDay()
    {
        var s = BuildSnapshot();

        Assert.Equal(3, s.Daily.Count);
        var sep1 = s.Daily.Single(d => d.Date == new DateTime(2026, 9, 1));
        var sep2 = s.Daily.Single(d => d.Date == new DateTime(2026, 9, 2));
        var sep3 = s.Daily.Single(d => d.Date == new DateTime(2026, 9, 3));

        Assert.Equal(1000 + 10_000 + 100, sep1.Totals.Total);
        Assert.Equal(200 + 62_500, sep2.Totals.Total);
        Assert.Equal(26_000, sep3.Totals.Total);
    }

    [Fact]
    public void GroupsProjectsByCwdNotFolderName()
    {
        var s = BuildSnapshot();

        Assert.Equal(2, s.Projects.Count);
        var demo = s.Projects.Single(p => p.DisplayName == "demo-app");
        Assert.Equal(@"d:\Repositories\demo-app", demo.FullPath, ignoreCase: true);
        Assert.Equal(2, demo.Sessions);
        Assert.Equal(1000 + 10_000 + 100 + 200 + 62_500, demo.Totals.Total);

        var other = s.Projects.Single(p => p.DisplayName == "other");
        Assert.Equal(26_000, other.Totals.Total);
    }

    [Fact]
    public void GroupsByModelWithUnknownKeptSeparate()
    {
        var s = BuildSnapshot();

        Assert.Equal(4, s.Models.Count);
        Assert.Equal("claude-opus-5", s.Models[0].Model); // largest total
        Assert.Contains(s.Models, m => m.Model == "claude-future-9" && m.HasUnknownCost);
    }

    [Fact]
    public void SessionsCoverAllFixtureFiles()
    {
        var s = BuildSnapshot();

        Assert.Equal(3, s.Sessions.Count);
        Assert.All(s.Sessions, sess => Assert.NotEqual(0, sess.Messages));
        var newest = s.Sessions[0];
        Assert.Equal("a1000000-0000-4000-8000-000000000003", newest.SessionId);
        Assert.Equal("other", newest.ProjectDisplayName);
    }

    [Fact]
    public void RollingWindowsUseNowAsReference()
    {
        var s = BuildSnapshot();

        // Now = Sep 3 12:00Z. 5h window starts Sep 3 07:00Z -> only the 08:15 haiku record.
        Assert.Equal(26_000, s.FiveHourWindow.Totals.Total);
        // 7-day window includes everything.
        Assert.Equal(99_800, s.SevenDayWindow.Totals.Total);
        Assert.Equal(Now.AddDays(-7), s.SevenDayWindow.WindowStart);
    }
}
