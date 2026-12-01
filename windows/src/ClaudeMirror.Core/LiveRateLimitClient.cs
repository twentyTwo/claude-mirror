using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeMirror.Core;

/// <summary>
/// Fetches the live 5-hour / weekly rate limits from Anthropic's OAuth usage
/// endpoint — the same numbers Claude Code's /usage shows — reusing the
/// credentials Claude Code already stores in ~/.claude/.credentials.json.
/// No separate login or API key. Returns null (never throws) when not signed
/// in, rate-limited, or on any failure; callers fall back to the local cache.
///
/// The access token lives 8 hours, so it has usually expired when Mirror starts
/// at logon, before Claude Code has run. Mirror then renews it the way Claude Code
/// does — same client, same lock, same compare-and-swap save — so the two share
/// one sign-in without spending each other's refresh token.
/// </summary>
public sealed class LiveRateLimitClient
{
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    private const string BetaHeader = "oauth-2025-04-20";

    // Claude Code's production OAuth client: the endpoint and client id its own refresh sends.
    // Without the client id the endpoint rejects the request as malformed.
    private const string TokenUrl = "https://platform.claude.com/v1/oauth/token";
    private const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";

    private static readonly HttpClient DefaultHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly string _claudeDirectory;
    private readonly HttpClient _http;
    private long _cooldownUntilUtcMs;
    private int _rateLimitedStrikes;

    /// <summary>Wait after the <paramref name="strikes"/>-th 429 in a row: doubles from 1 minute, capped at 15.</summary>
    public static TimeSpan RateLimitedBackoff(int strikes) =>
        TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(strikes, 1, 5) - 1)));
    private long _refreshCooldownUntilUtcMs;

    public LiveRateLimitClient(string claudeDirectory, HttpClient? http = null)
    {
        _claudeDirectory = claudeDirectory;
        _http = http ?? DefaultHttp;
    }

    public async Task<RateLimitInfo?> FetchAsync(CancellationToken ct = default)
    {
        if (NowMs < Interlocked.Read(ref _cooldownUntilUtcMs)) return null;

        var creds = await LoadCredentialsAsync(ct);
        if (creds is null) return null;

        if (IsExpired(creds))
        {
            creds = await RefreshAsync(creds, ct);
            if (creds is null) return null;
        }

        var (status, body) = await GetUsageAsync(creds.AccessToken, viaCurl: false, ct);

        if (status == 401)
        {
            var refreshed = await RefreshAsync(creds, ct);
            if (refreshed is not null)
            {
                creds = refreshed;
                (status, body) = await GetUsageAsync(creds.AccessToken, viaCurl: false, ct);
            }
        }

        if (status == 403 && body.Contains("Request not allowed", StringComparison.Ordinal))
        {
            // Anthropic's edge fingerprints the TLS ClientHello; .NET's handshake
            // can be rejected where curl's is accepted (observed with Node fetch).
            (status, body) = await GetUsageAsync(creds.AccessToken, viaCurl: true, ct);
        }

        if (status == 429)
        {
            // Other tools poll the same endpoint, so a fixed short wait kept it throttled.
            // Back off 1, 2, 4, 8 then 15 minutes until a fetch gets through.
            var strikes = Interlocked.Increment(ref _rateLimitedStrikes);
            Interlocked.Exchange(ref _cooldownUntilUtcMs, NowMs + (long)RateLimitedBackoff(strikes).TotalMilliseconds);
            return null;
        }

        if (status != 200) return null;
        Interlocked.Exchange(ref _rateLimitedStrikes, 0);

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

    private sealed record OAuthTokens(
        string AccessToken, string RefreshToken, long ExpiresAtMs, IReadOnlyList<string> Scopes, long? RefreshTokenExpiresAtMs = null);

    private string CredentialsPath => Path.Combine(_claudeDirectory, ".credentials.json");

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static bool IsExpired(OAuthTokens c) => NowMs >= c.ExpiresAtMs - 60_000;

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
            var scopes = oauth.TryGetProperty("scopes", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : new List<string>();
            if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) return null;
            return new OAuthTokens(access!, refresh!, expires, scopes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Renews the access token as Claude Code does: under its refresh lock, after
    /// re-reading the file (Claude Code may have renewed it already), then saving the
    /// rotated refresh token back for Claude Code. Null when the lock is busy or the
    /// renewal fails.
    /// </summary>
    private async Task<OAuthTokens?> RefreshAsync(OAuthTokens seen, CancellationToken ct)
    {
        if (NowMs < Interlocked.Read(ref _refreshCooldownUntilUtcMs)) return null;

        // Busy means Claude Code is renewing right now; its new token is on disk by the next poll.
        using var refreshLock = OAuthRefreshLock.TryAcquire(_claudeDirectory);
        if (refreshLock is null) return null;

        var current = await LoadCredentialsAsync(ct);
        if (current is null) return null;
        if (current.AccessToken != seen.AccessToken && !IsExpired(current)) return current;

        var (status, renewed) = await PostRefreshAsync(current, ct);
        if (renewed is null)
        {
            // A rejected grant stays rejected until Claude Code signs in again: back off.
            if (status is >= 400 and < 500)
                Interlocked.Exchange(ref _refreshCooldownUntilUtcMs, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds());
            return null;
        }

        await SaveAsync(current.RefreshToken, renewed, ct);
        return renewed;
    }

    private async Task<(int Status, OAuthTokens? Tokens)> PostRefreshAsync(OAuthTokens creds, CancellationToken ct)
    {
        try
        {
            var request = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = creds.RefreshToken,
                ["client_id"] = ClientId,
            };
            if (creds.Scopes.Count > 0) request["scope"] = string.Join(' ', creds.Scopes);

            using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(TokenUrl, content, ct);
            if (!response.IsSuccessStatusCode) return ((int)response.StatusCode, null);

            var now = DateTimeOffset.UtcNow;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var access = ReadString(root, "access_token");
            if (string.IsNullOrEmpty(access) || !root.TryGetProperty("expires_in", out var e) || !e.TryGetDouble(out var expiresIn))
                return (200, null);

            // No new refresh token in the response means the old one stays valid, as Claude Code assumes.
            var refresh = ReadString(root, "refresh_token") is { Length: > 0 } r ? r : creds.RefreshToken;
            long? refreshExpires = root.TryGetProperty("refresh_token_expires_in", out var re) && re.TryGetDouble(out var reSeconds)
                ? now.AddSeconds(reSeconds).ToUnixTimeMilliseconds()
                : null;
            IReadOnlyList<string> scopes = ReadString(root, "scope") is { } s
                ? s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : creds.Scopes;
            return (200, new OAuthTokens(access, refresh, now.AddSeconds(expiresIn).ToUnixTimeMilliseconds(), scopes, refreshExpires));
        }
        catch
        {
            return (0, null);
        }
    }

    private static string? ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>
    /// Writes the renewed tokens back for Claude Code, keeping every other field.
    /// Compare-and-swap like Claude Code's own save: it only replaces the refresh
    /// token this renewal spent, never one someone else stored in the meantime.
    /// </summary>
    private async Task SaveAsync(string spentRefreshToken, OAuthTokens renewed, CancellationToken ct)
    {
        try
        {
            var text = await File.ReadAllTextAsync(CredentialsPath, ct);
            if (JsonNode.Parse(text) is not JsonObject root || root["claudeAiOauth"] is not JsonObject oauth) return;
            var stored = oauth["refreshToken"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            if (stored.Length > 0 && stored != spentRefreshToken) return;

            oauth["accessToken"] = renewed.AccessToken;
            oauth["refreshToken"] = renewed.RefreshToken;
            oauth["expiresAt"] = renewed.ExpiresAtMs;
            if (renewed.RefreshTokenExpiresAtMs is { } refreshExpires) oauth["refreshTokenExpiresAt"] = refreshExpires;
            if (renewed.Scopes.Count > 0)
                oauth["scopes"] = new JsonArray(renewed.Scopes.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

            WriteReplacing(CredentialsPath, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = text.Contains('\n'),
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // The renewed token still serves this fetch. If the server rotated the
            // refresh token, Claude Code's copy is now spent and it will ask to /login.
        }
    }

    /// <summary>Writes through a temp file and a rename, so Claude Code never reads a half-written file.</summary>
    private static void WriteReplacing(string path, string contents)
    {
        var temp = path + ".mirror-tmp";
        File.WriteAllText(temp, contents);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(temp);
            File.WriteAllText(path, contents);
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
                using var response = await _http.SendAsync(request, ct);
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

/// <summary>
/// Claude Code's cross-process lock around an OAuth refresh: proper-lockfile style
/// directories, ~/.claude/.oauth_refresh.lock and the legacy ~/.claude.lock, created
/// exclusively and treated as abandoned once their mtime is 60 s old. Holding both
/// means no Claude Code process is spending the same refresh token at the same time.
/// </summary>
internal sealed class OAuthRefreshLock : IDisposable
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private readonly List<string> _held;

    private OAuthRefreshLock(List<string> held) => _held = held;

    public static OAuthRefreshLock? TryAcquire(string claudeDirectory)
    {
        var dir = claudeDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var held = new List<string>(2);
        foreach (var path in new[] { Path.Combine(dir, ".oauth_refresh.lock"), dir + ".lock" })
        {
            if (!TryTake(path))
            {
                Release(held);
                return null;
            }
            held.Add(path);
        }
        return new OAuthRefreshLock(held);
    }

    public void Dispose() => Release(_held);

    private static bool TryTake(string path)
    {
        try
        {
            if (CreateExclusive(path)) return true;
            // Left behind by a holder that died: take it over, as proper-lockfile does.
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) < StaleAfter) return false;
            Directory.Delete(path, recursive: true);
            return CreateExclusive(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Release(List<string> held)
    {
        foreach (var path in held)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Goes stale after 60 s, after which Claude Code takes it over.
            }
        }
        held.Clear();
    }

    /// <summary>mkdir that fails when the directory already exists: the atomic step the lock rests on.</summary>
    private static bool CreateExclusive(string path)
    {
        if (OperatingSystem.IsWindows()) return CreateDirectoryW(path, IntPtr.Zero);
        if (Directory.Exists(path)) return false;
        Directory.CreateDirectory(path);
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);
}
