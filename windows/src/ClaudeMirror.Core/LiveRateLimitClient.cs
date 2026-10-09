using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeMirror.Core;

/// <summary>
/// Fetches the live 5-hour / weekly rate limits from Anthropic's OAuth usage
/// endpoint — the same numbers Claude Code's /usage shows — reusing the
/// credentials Claude Code already stores in ~/.claude/.credentials.json.
/// No separate login or API key. Returns null (never throws) when not signed
/// in, rate-limited, or on any failure; callers fall back to the local cache.
/// </summary>
public sealed class LiveRateLimitClient
{
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    private const string TokenUrl = "https://console.anthropic.com/v1/oauth/token";
    private const string BetaHeader = "oauth-2025-04-20";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly string _claudeDirectory;
    private long _cooldownUntilUtcMs;

    public LiveRateLimitClient(string claudeDirectory) => _claudeDirectory = claudeDirectory;

    public async Task<RateLimitInfo?> FetchAsync(CancellationToken ct = default)
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < Interlocked.Read(ref _cooldownUntilUtcMs)) return null;

        var creds = await LoadCredentialsAsync(ct);
        if (creds is null) return null;

        if (IsExpired(creds))
        {
            // Claude Code rotates the token itself — re-read before refreshing.
            var fresh = await LoadCredentialsAsync(ct);
            if (fresh is not null && !IsExpired(fresh))
                creds = fresh;
            else
            {
                var refreshed = await RefreshTokenAsync(creds, ct);
                if (refreshed is null) return null;
                creds = refreshed;
            }
        }

        var (status, body) = await GetUsageAsync(creds.AccessToken, viaCurl: false, ct);

        if (status == 401)
        {
            var refreshed = await RefreshTokenAsync(creds, ct);
            if (refreshed is not null)
                (status, body) = await GetUsageAsync(refreshed.AccessToken, viaCurl: false, ct);
        }

        if (status == 403 && body.Contains("Request not allowed", StringComparison.Ordinal))
        {
            // Anthropic's edge fingerprints the TLS ClientHello; .NET's handshake
            // can be rejected where curl's is accepted (observed with Node fetch).
            (status, body) = await GetUsageAsync(creds.AccessToken, viaCurl: true, ct);
        }

        if (status == 429)
        {
            Interlocked.Exchange(ref _cooldownUntilUtcMs, DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeMilliseconds());
            return null;
        }

        if (status != 200) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            return RateLimitReader.ParseUtilization(doc.RootElement, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record OAuthTokens(string AccessToken, string RefreshToken, long ExpiresAtMs);

    private string CredentialsPath => Path.Combine(_claudeDirectory, ".credentials.json");

    private static bool IsExpired(OAuthTokens c) =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= c.ExpiresAtMs - 60_000;

    private async Task<OAuthTokens?> LoadCredentialsAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(CredentialsPath)) return null;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(CredentialsPath, ct));
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth)) return null;
            var access = oauth.TryGetProperty("accessToken", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var refresh = oauth.TryGetProperty("refreshToken", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var expires = oauth.TryGetProperty("expiresAt", out var e) && e.TryGetInt64(out var ms) ? ms : 0;
            if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) return null;
            return new OAuthTokens(access!, refresh!, expires);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Exchanges the refresh token; persists the rotated token back to the credentials file, preserving all other JSON content.</summary>
    private async Task<OAuthTokens?> RefreshTokenAsync(OAuthTokens creds, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = creds.RefreshToken, grant_type = "refresh_token" }),
                Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(TokenUrl, content, ct);
            if (!response.IsSuccessStatusCode) return null;

            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            var access = json?["access_token"]?.GetValue<string>();
            var expiresIn = json?["expires_in"]?.GetValue<double>();
            if (string.IsNullOrEmpty(access) || expiresIn is null) return null;

            var updated = new OAuthTokens(access!, creds.RefreshToken,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(expiresIn.Value * 1000));

            try
            {
                if (JsonNode.Parse(await File.ReadAllTextAsync(CredentialsPath, ct)) is { } root &&
                    root["claudeAiOauth"] is JsonObject oauth)
                {
                    oauth["accessToken"] = updated.AccessToken;
                    oauth["expiresAt"] = updated.ExpiresAtMs;
                    await File.WriteAllTextAsync(CredentialsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
                }
            }
            catch (IOException)
            {
                // Losing the write-back only costs us a refresh next time.
            }

            return updated;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Status, string Body)> GetUsageAsync(string accessToken, bool viaCurl, CancellationToken ct)
    {
        if (!viaCurl)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Headers.Add("anthropic-beta", BetaHeader);
                using var response = await Http.SendAsync(request, ct);
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            }
            catch
            {
                return (0, string.Empty);
            }
        }

        // curl.exe ships with Windows 10+.
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl",
                Arguments = $"-s -m 10 -w \"\\n%{{http_code}}\" \"{UsageUrl}\" " +
                            $"-H \"Authorization: Bearer {accessToken}\" " +
                            $"-H \"anthropic-beta: {BetaHeader}\" -H \"Content-Type: application/json\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return (0, string.Empty);
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var lastNewline = output.LastIndexOf('\n');
            if (lastNewline < 0) return (0, string.Empty);
            var body = output[..lastNewline].TrimEnd('\r');
            var statusText = output[(lastNewline + 1)..].Trim();
            return (int.TryParse(statusText, out var status) ? status : 0, body);
        }
        catch
        {
            return (0, string.Empty);
        }
    }
}
