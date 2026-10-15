using System.Text.Json.Nodes;

namespace ClaudeMirror.Core;

/// <summary>The parts of a Lemon Squeezy License API reply the app acts on.</summary>
/// <param name="Ok">activated / valid / deactivated, depending on the call.</param>
/// <param name="Status">The key's status: active, inactive, expired or disabled.</param>
public sealed record LicenseResponse(
    bool Ok, string? Error, string? Status, string? InstanceId, string? CustomerEmail, long StoreId, long ProductId);

/// <summary>
/// Calls Lemon Squeezy's public License API (activate / validate / deactivate).
/// It needs no API key: the license key itself is the credential. Returns null
/// (never throws) when the server can't be reached, so callers keep their
/// current state; a reply that rejects the key comes back with Ok = false.
/// </summary>
public sealed class LicenseClient
{
    private const string BaseUrl = "https://api.lemonsqueezy.com/v1/licenses/";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public Task<LicenseResponse?> ActivateAsync(string key, string instanceName, CancellationToken ct = default) =>
        PostAsync("activate", "activated", new() { ["license_key"] = key, ["instance_name"] = instanceName }, ct);

    public Task<LicenseResponse?> ValidateAsync(string key, string instanceId, CancellationToken ct = default) =>
        PostAsync("validate", "valid", new() { ["license_key"] = key, ["instance_id"] = instanceId }, ct);

    public Task<LicenseResponse?> DeactivateAsync(string key, string instanceId, CancellationToken ct = default) =>
        PostAsync("deactivate", "deactivated", new() { ["license_key"] = key, ["instance_id"] = instanceId }, ct);

    private static async Task<LicenseResponse?> PostAsync(string action, string okField, Dictionary<string, string> form, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + action) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Add("Accept", "application/json");
            using var response = await Http.SendAsync(request, ct);
            // 4xx carries a JSON answer about the key (not found, limit reached); 5xx and
            // throttling are the server's problem, not the key's.
            if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429) return null;
            return Parse(await response.Content.ReadAsStringAsync(ct), okField);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads a License API reply; null when the body isn't one.</summary>
    public static LicenseResponse? Parse(string body, string okField)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject root) return null;
            var meta = root["meta"] as JsonObject;
            return new LicenseResponse(
                Ok: root[okField]?.GetValue<bool>() ?? false,
                Error: root["error"]?.GetValue<string>(),
                Status: root["license_key"]?["status"]?.GetValue<string>(),
                InstanceId: root["instance"]?["id"]?.GetValue<string>(),
                CustomerEmail: meta?["customer_email"]?.GetValue<string>(),
                StoreId: meta?["store_id"]?.GetValue<long>() ?? 0,
                ProductId: meta?["product_id"]?.GetValue<long>() ?? 0);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
