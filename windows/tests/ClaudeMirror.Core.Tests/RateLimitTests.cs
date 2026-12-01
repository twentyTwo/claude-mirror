using Xunit;

namespace ClaudeMirror.Core.Tests;

public class RateLimitReaderTests : FixtureBase
{
    private static string TempHomeWithUtilization(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".claude.json"), json);
        return dir;
    }

    private const string SampleJson = """
        {
          "cachedUsageUtilization": {
            "fetchedAtMs": 1788665484362,
            "accountUuid": "00000000-0000-4000-8000-0000000000aa",
            "utilization": {
              "five_hour": {
                "utilization": 24,
                "resets_at": "2026-09-06T07:29:59.722050+00:00",
                "limit_dollars": null,
                "used_dollars": null,
                "remaining_dollars": null,
                "locked_reason": null
              },
              "seven_day": {
                "utilization": 24,
                "resets_at": "2026-09-11T11:59:59.722070+00:00"
              },
              "limits": [
                { "kind": "session", "group": "session", "percent": 24, "severity": "normal", "resets_at": "2026-09-06T07:29:59.722050+00:00", "scope": null, "is_active": true },
                { "kind": "weekly_all", "group": "weekly", "percent": 24, "severity": "normal", "resets_at": "2026-09-11T11:59:59.722070+00:00", "scope": null, "is_active": false }
              ]
            }
          }
        }
        """;

    [Fact]
    public void ReadsCachedUtilization()
    {
        var home = TempHomeWithUtilization(SampleJson);
        try
        {
            var info = RateLimitReader.Read(home);

            Assert.NotNull(info);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1788665484362), info!.FetchedAt);
            Assert.Equal(24, info.FiveHour!.UtilizationPercent);
            Assert.Equal(new DateTimeOffset(2026, 9, 6, 7, 29, 59, TimeSpan.Zero), info.FiveHour.ResetsAt!.Value, precision: TimeSpan.FromSeconds(1));
            Assert.Equal(24, info.SevenDay!.UtilizationPercent);
            Assert.Equal(2, info.Limits.Count);
            Assert.Equal("session", info.DrivingLimit!.Kind);
            Assert.Equal(24, info.DrivingPercent);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void MissingCacheYieldsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, ".claude.json"), """{"other": true}""");
            Assert.Null(RateLimitReader.Read(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MissingFileYieldsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { Assert.Null(RateLimitReader.Read(dir)); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ReadsFloatUtilizationAndFallsBackToLimitsArray()
    {
        // Shape returned live by api.anthropic.com/api/oauth/usage: floats in
        // the flat windows, or windows nulled with percents only in limits[].
        var liveShape = """
            {
              "five_hour": { "utilization": 12.0, "resets_at": "2026-09-06T12:40:00Z" },
              "seven_day": { "utilization": 31.0, "resets_at": "2026-09-11T12:00:00Z" },
              "limits": [
                { "kind": "session", "group": "session", "percent": 12, "severity": "normal", "resets_at": "2026-09-06T12:40:00Z", "is_active": false },
                { "kind": "weekly_all", "group": "weekly", "percent": 31, "severity": "normal", "resets_at": "2026-09-11T12:00:00Z", "is_active": true }
              ]
            }
            """;
        using var doc1 = System.Text.Json.JsonDocument.Parse(liveShape);
        var info = RateLimitReader.ParseUtilization(doc1.RootElement, DateTimeOffset.UtcNow);

        Assert.Equal(12, info!.EffectiveFiveHourPercent);
        Assert.Equal(31, info.EffectiveSevenDayPercent);
        Assert.Equal(31, info.DrivingPercent); // weekly is the active limit

        // Flat windows absent entirely: percents still resolve from limits[].
        var noWindows = """
            {
              "limits": [
                { "kind": "session", "group": "session", "percent": 44, "severity": "warning", "is_active": true },
                { "kind": "weekly_all", "group": "weekly", "percent": 8, "severity": "normal", "is_active": false }
              ]
            }
            """;
        using var doc2 = System.Text.Json.JsonDocument.Parse(noWindows);
        var info2 = RateLimitReader.ParseUtilization(doc2.RootElement, DateTimeOffset.UtcNow);

        Assert.Null(info2!.FiveHour);
        Assert.Equal(44, info2.EffectiveFiveHourPercent);
        Assert.Equal(8, info2.EffectiveSevenDayPercent);
        var pressure = UsagePressure.FromRateLimits(info2);
        Assert.Equal(UsagePressureState.Warning, pressure.State); // severity from the active session limit
    }

    [Fact]
    public void PressureUsesRealPercentAndSeverity()
    {
        var info = RateLimitReader.Read(TempHomeWithUtilization(SampleJson))!;
        var p = UsagePressure.FromRateLimits(info);

        Assert.Equal(0.24, p.FiveHourFraction!.Value, precision: 9);
        Assert.Equal(0.24, p.WeeklyFraction!.Value, precision: 9);
        Assert.Equal(UsagePressureState.Ok, p.State);
    }

    [Fact]
    public void AsOfRollsOverWindowsWhoseResetHasPassed()
    {
        // Sample resets: 5-hour 2026-09-06 07:29:59Z, weekly 2026-09-11 11:59:59Z.
        var info = RateLimitReader.Read(TempHomeWithUtilization(SampleJson))!;

        // Before either reset: unchanged.
        var early = info.AsOf(new DateTimeOffset(2026, 9, 6, 6, 0, 0, TimeSpan.Zero));
        Assert.Equal(24, early.EffectiveFiveHourPercent);
        Assert.Equal(24, early.EffectiveSevenDayPercent);

        Assert.False(early.FiveHourUnknownSinceReset);
        Assert.False(early.WeeklyUnknownSinceReset);

        // Weeks later (a days-old Claude Code cache): both windows reset since the
        // reading, so what was used since is unknown — not 0%, which claimed a free week.
        var later = info.AsOf(new DateTimeOffset(2026, 9, 26, 9, 0, 0, TimeSpan.Zero));
        Assert.True(later.FiveHourUnknownSinceReset);
        Assert.True(later.WeeklyUnknownSinceReset);
        Assert.Null(later.EffectiveFiveHourPercent);
        Assert.Null(later.EffectiveFiveHourResetsAt); // next 5-hour window starts on next use
        Assert.Null(later.EffectiveSevenDayPercent);
        Assert.Equal(new DateTimeOffset(2026, 10, 2, 11, 59, 59, TimeSpan.Zero), later.EffectiveSevenDayResetsAt!.Value, precision: TimeSpan.FromSeconds(1));
        Assert.Empty(later.Limits);
        var pressure = UsagePressure.FromRateLimits(later);
        Assert.Null(pressure.FiveHourFraction);
        Assert.Null(pressure.WeeklyFraction);
        Assert.Equal(UsagePressureState.Unknown, pressure.State);

        // Rolling again later keeps it unknown and the weekly reset on its cadence.
        var again = later.AsOf(new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero));
        Assert.Null(again.EffectiveSevenDayPercent);
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 11, 59, 59, TimeSpan.Zero), again.EffectiveSevenDayResetsAt!.Value, precision: TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void AsOfOnlyBlanksTheWindowThatReset()
    {
        // 5-hour reset 2026-09-06 07:29:59Z has passed; weekly 2026-09-11 has not.
        var info = RateLimitReader.Read(TempHomeWithUtilization(SampleJson))!;
        var later = info.AsOf(new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero));

        Assert.True(later.FiveHourUnknownSinceReset);
        Assert.Null(later.EffectiveFiveHourPercent);
        Assert.False(later.WeeklyUnknownSinceReset);
        Assert.Equal(24, later.EffectiveSevenDayPercent);
    }

    [Fact]
    public void LiveLimitsStoreRoundTripsAReading()
    {
        var path = Path.Combine(Path.GetTempPath(), "mirror-live-" + Guid.NewGuid().ToString("N"), "live-limits.json");
        var store = new LiveLimitsStore(path);
        Assert.Null(store.Load());

        var info = RateLimitReader.Read(TempHomeWithUtilization(SampleJson))!;
        store.Save(info);
        var loaded = store.Load()!;

        Assert.Equal(info.FetchedAt, loaded.FetchedAt);
        Assert.Equal(info.EffectiveFiveHourPercent, loaded.EffectiveFiveHourPercent);
        Assert.Equal(info.EffectiveSevenDayPercent, loaded.EffectiveSevenDayPercent);
        Assert.Equal(info.EffectiveSevenDayResetsAt, loaded.EffectiveSevenDayResetsAt);
        Assert.Equal(info.Limits, loaded.Limits);

        File.WriteAllText(path, "not json");
        Assert.Null(store.Load());
    }

    [Fact]
    public void PluginLimitsAreReadFromTheNewestStoreFile()
    {
        var claudeDir = Path.Combine(Path.GetTempPath(), "mirror-plugin-" + Guid.NewGuid().ToString("N"));
        var store = Directory.CreateDirectory(Path.Combine(claudeDir, "plugins", "store")).FullName;
        Assert.Null(PluginLimitsReader.Read(claudeDir));

        var old = Path.Combine(store, "usage-band_claude-usage-band-aaaa.json");
        File.WriteAllText(old, """{ "limits": [ { "kind": "five_hour", "percentUsed": 90 } ] }""");
        File.SetLastWriteTimeUtc(old, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        var current = Path.Combine(store, "usage-band_claude-usage-band-bbbb.json");
        File.WriteAllText(current, """
            {
              "limits": [
                { "kind": "five_hour", "percentUsed": 23.4, "resetsAt": "2026-12-01T18:50:00.000Z" },
                { "kind": "seven_day", "percentUsed": 30, "resetsAt": "2026-12-04T12:00:00.000Z" }
              ]
            }
            """);
        var savedAt = new DateTime(2026, 12, 1, 15, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(current, savedAt);
        File.WriteAllText(Path.Combine(store, "other-plugin_x.json"), """{ "limits": [] }""");

        var info = PluginLimitsReader.Read(claudeDir)!;

        Assert.Equal(new DateTimeOffset(savedAt), info.FetchedAt);
        Assert.Equal(23, info.EffectiveFiveHourPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 18, 50, 0, TimeSpan.Zero), info.EffectiveFiveHourResetsAt);
        Assert.Equal(30, info.EffectiveSevenDayPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero), info.EffectiveSevenDayResetsAt);
    }

    [Theory]
    [InlineData("""{ "limits": [] }""")]
    [InlineData("""{ "limits": [ { "kind": "five_hour" } ] }""")]
    [InlineData("""{ "other": 1 }""")]
    [InlineData("""[ 1, 2 ]""")]
    public void PluginLimitsWithoutAWindowAreIgnored(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Null(PluginLimitsReader.Parse(doc.RootElement, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 15)]
    [InlineData(40, 15)]
    public void RateLimitedBackoffDoublesUpToFifteenMinutes(int strikes, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), LiveRateLimitClient.RateLimitedBackoff(strikes));

    [Fact]
    public void WeeklyFallbackPrefersAllModelsEntry()
    {
        var json = """
            {
              "limits": [
                { "kind": "weekly_opus", "group": "weekly", "percent": 90, "severity": "warning", "is_active": false },
                { "kind": "weekly_all", "group": "weekly", "percent": 20, "severity": "normal", "is_active": false }
              ]
            }
            """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var info = RateLimitReader.ParseUtilization(doc.RootElement, DateTimeOffset.UtcNow);

        Assert.Equal(20, info!.EffectiveSevenDayPercent);
    }

    [Theory]
    [InlineData("warning", UsagePressureState.Warning)]
    [InlineData("critical", UsagePressureState.High)]
    [InlineData("locked", UsagePressureState.High)]
    [InlineData("normal", UsagePressureState.High)] // 95% but normal severity -> still High by threshold
    public void SeverityOverridesOrCombinesWithThresholds(string severity, UsagePressureState expected)
    {
        var json = SampleJson
            .Replace("\"percent\": 24, \"severity\": \"normal\"", $"\"percent\": 95, \"severity\": \"{severity}\"")
            .Replace("\"utilization\": 24", "\"utilization\": 95");
        var info = RateLimitReader.Read(TempHomeWithUtilization(json))!;
        var p = UsagePressure.FromRateLimits(info);
        Assert.Equal(expected, p.State);
    }
}
