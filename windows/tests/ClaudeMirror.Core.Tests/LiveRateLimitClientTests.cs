using System.Text.Json;
using Xunit;

namespace ClaudeMirror.Core.Tests;

public class LiveRateLimitClientTests
{
    private static readonly string ApiShapeJson = """
        {
          "five_hour": { "utilization": 61, "resets_at": "2026-09-06T15:30:00Z", "limit_dollars": null, "used_dollars": null, "remaining_dollars": null, "locked_reason": null },
          "seven_day": { "utilization": 43, "resets_at": "2026-09-11T11:59:59Z" },
          "limits": [
            { "kind": "session", "group": "session", "percent": 61, "severity": "warning", "resets_at": "2026-09-06T15:30:00Z", "scope": null, "is_active": true },
            { "kind": "weekly_all", "group": "weekly", "percent": 43, "severity": "normal", "resets_at": "2026-09-11T11:59:59Z", "scope": null, "is_active": false }
          ]
        }
        """;

    [Fact]
    public void ParsesApiResponseShape()
    {
        using var doc = JsonDocument.Parse(ApiShapeJson);
        var info = RateLimitReader.ParseUtilization(doc.RootElement, DateTimeOffset.UtcNow);

        Assert.NotNull(info);
        Assert.Equal(61, info!.FiveHour!.UtilizationPercent);
        Assert.Equal(43, info.SevenDay!.UtilizationPercent);
        Assert.Equal("session", info.DrivingLimit!.Kind);
        Assert.Equal("warning", info.DrivingLimit.Severity);
        Assert.Equal(61, info.DrivingPercent);

        var pressure = UsagePressure.FromRateLimits(info);
        Assert.Equal(UsagePressureState.Warning, pressure.State);
        Assert.Equal(0.61, pressure.FiveHourFraction!.Value, precision: 9);
        Assert.Equal(0.43, pressure.WeeklyFraction!.Value, precision: 9);
    }

    [Fact]
    public void NonObjectPayloadYieldsNull()
    {
        using var doc = JsonDocument.Parse("[1,2]");
        Assert.Null(RateLimitReader.ParseUtilization(doc.RootElement, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task MissingCredentialsFileYieldsNullQuietly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var client = new LiveRateLimitClient(dir);
            Assert.Null(await client.FetchAsync());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
