using Xunit;

namespace ClaudeLens.Core.Tests;

public class RateLimitReaderTests : FixtureBase
{
    private static string TempHomeWithUtilization(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudelens-tests-" + Guid.NewGuid().ToString("N"));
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
        var dir = Path.Combine(Path.GetTempPath(), "claudelens-tests-" + Guid.NewGuid().ToString("N"));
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
        var dir = Path.Combine(Path.GetTempPath(), "claudelens-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { Assert.Null(RateLimitReader.Read(dir)); }
        finally { Directory.Delete(dir, recursive: true); }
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
