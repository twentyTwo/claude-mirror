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

    /// <summary>Answers the token and usage endpoints in place of Anthropic, recording what was asked.</summary>
    private sealed class FakeAnthropic : HttpMessageHandler
    {
        public List<string> TokenRequests { get; } = new();
        public List<string?> UsageTokens { get; } = new();
        public Action? OnTokenRequest { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth/token")
            {
                TokenRequests.Add(await request.Content!.ReadAsStringAsync(ct));
                OnTokenRequest?.Invoke();
                return Json("""
                    { "access_token": "new-access", "refresh_token": "new-refresh", "expires_in": 28800,
                      "refresh_token_expires_in": 2592000, "scope": "user:inference user:profile" }
                    """);
            }
            UsageTokens.Add(request.Headers.Authorization?.Parameter);
            return Json(ApiShapeJson);
        }

        private static HttpResponseMessage Json(string body) =>
            new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    /// <summary>A Claude config dir with an access token that expired an hour ago, next to fields Mirror must keep.</summary>
    private sealed class ExpiredLogin : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N"));
        public string CredentialsPath => Path.Combine(Dir, ".credentials.json");
        public string LockPath => Path.Combine(Dir, ".oauth_refresh.lock");
        public string LegacyLockPath => Dir + ".lock";

        public ExpiredLogin()
        {
            Directory.CreateDirectory(Dir);
            var expired = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
            File.WriteAllText(CredentialsPath, """
                {"claudeAiOauth":{"accessToken":"old-access","refreshToken":"old-refresh","expiresAt":EXPIRED,"scopes":["user:inference","user:profile"],"subscriptionType":"max","rateLimitTier":"default_claude_max_20x"},"mcpOAuth":{"server|1":{"accessToken":"mcp-token","url":"https://example.com/a?b=1&c=2"}}}
                """.Replace("EXPIRED", expired.ToString()));
        }

        public JsonElement OAuth => JsonDocument.Parse(File.ReadAllText(CredentialsPath)).RootElement.GetProperty("claudeAiOauth");

        public void Dispose()
        {
            if (Directory.Exists(LegacyLockPath)) Directory.Delete(LegacyLockPath, recursive: true);
            Directory.Delete(Dir, recursive: true);
        }
    }

    [Fact]
    public async Task ExpiredTokenIsRenewedAndSavedForClaudeCode()
    {
        using var login = new ExpiredLogin();
        var api = new FakeAnthropic();

        var info = await new LiveRateLimitClient(login.Dir, new HttpClient(api)).FetchAsync();

        Assert.Equal(61, info!.EffectiveFiveHourPercent);
        Assert.Equal(new string?[] { "new-access" }, api.UsageTokens);

        // Sent like Claude Code's own refresh: its client id and the stored scopes.
        var sent = JsonDocument.Parse(Assert.Single(api.TokenRequests)).RootElement;
        Assert.Equal("refresh_token", sent.GetProperty("grant_type").GetString());
        Assert.Equal("old-refresh", sent.GetProperty("refresh_token").GetString());
        Assert.Equal("9d1c250a-e61b-44d9-88ed-5944d1962f5e", sent.GetProperty("client_id").GetString());
        Assert.Equal("user:inference user:profile", sent.GetProperty("scope").GetString());

        // The rotated refresh token is saved for Claude Code; everything else is kept.
        var oauth = login.OAuth;
        Assert.Equal("new-access", oauth.GetProperty("accessToken").GetString());
        Assert.Equal("new-refresh", oauth.GetProperty("refreshToken").GetString());
        Assert.InRange(oauth.GetProperty("expiresAt").GetInt64(),
            DateTimeOffset.UtcNow.AddHours(7).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddHours(9).ToUnixTimeMilliseconds());
        Assert.True(oauth.TryGetProperty("refreshTokenExpiresAt", out _));
        Assert.Equal("max", oauth.GetProperty("subscriptionType").GetString());
        var mcp = JsonDocument.Parse(File.ReadAllText(login.CredentialsPath)).RootElement.GetProperty("mcpOAuth").GetProperty("server|1");
        Assert.Equal("https://example.com/a?b=1&c=2", mcp.GetProperty("url").GetString());
        Assert.DoesNotContain("\\u0026", File.ReadAllText(login.CredentialsPath));

        Assert.False(Directory.Exists(login.LockPath));
        Assert.False(Directory.Exists(login.LegacyLockPath));
    }

    [Fact]
    public async Task RenewalWaitsWhileClaudeCodeHoldsTheRefreshLock()
    {
        using var login = new ExpiredLogin();
        Directory.CreateDirectory(login.LockPath);
        var before = File.ReadAllText(login.CredentialsPath);
        var api = new FakeAnthropic();

        Assert.Null(await new LiveRateLimitClient(login.Dir, new HttpClient(api)).FetchAsync());

        Assert.Empty(api.TokenRequests);
        Assert.Equal(before, File.ReadAllText(login.CredentialsPath));
        Assert.True(Directory.Exists(login.LockPath)); // not ours to release
        Assert.False(Directory.Exists(login.LegacyLockPath));
    }

    [Fact]
    public async Task AbandonedRefreshLockIsTakenOver()
    {
        using var login = new ExpiredLogin();
        Directory.CreateDirectory(login.LockPath);
        Directory.SetLastWriteTimeUtc(login.LockPath, DateTime.UtcNow.AddMinutes(-5));
        var api = new FakeAnthropic();

        Assert.NotNull(await new LiveRateLimitClient(login.Dir, new HttpClient(api)).FetchAsync());

        Assert.Single(api.TokenRequests);
        Assert.False(Directory.Exists(login.LockPath));
    }

    [Fact]
    public async Task RenewalNeverOverwritesATokenStoredMeanwhile()
    {
        using var login = new ExpiredLogin();
        var api = new FakeAnthropic
        {
            // Claude Code saves its own renewal while ours is in flight.
            OnTokenRequest = () => File.WriteAllText(login.CredentialsPath, File.ReadAllText(login.CredentialsPath)
                .Replace("old-access", "their-access").Replace("old-refresh", "their-refresh")),
        };

        Assert.NotNull(await new LiveRateLimitClient(login.Dir, new HttpClient(api)).FetchAsync());

        Assert.Equal("their-access", login.OAuth.GetProperty("accessToken").GetString());
        Assert.Equal("their-refresh", login.OAuth.GetProperty("refreshToken").GetString());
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
