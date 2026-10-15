namespace ClaudeMirror.Core;

/// <summary>
/// Free vs Pro. Pro unlocks the Insights page, personalized tips (Analyze with
/// Claude) and color themes. A key is activated online once, re-checked weekly,
/// and keeps working offline for a month since the last successful check.
/// </summary>
public static class License
{
    // From the Lemon Squeezy dashboard (Settings → Stores, and the product's page).
    // Not secrets: they only make sure a key belongs to this product.
    // TODO: fill in before release; 0 means licensing isn't set up and every key is refused.
    public const long StoreId = 0;
    public const long ProductId = 0;
    public const string CheckoutUrl = "https://claudemirror.lemonsqueezy.com/buy/REPLACE-WITH-VARIANT-ID";

    public static readonly TimeSpan RevalidateAfter = TimeSpan.FromDays(7);
    public static readonly TimeSpan OfflineGrace = TimeSpan.FromDays(30);

    public static bool IsPro(LicenseState? state, DateTimeOffset now) =>
        state is { Status: "active" } && now - state.LastValidatedUtc <= OfflineGrace;

    public static bool NeedsRevalidation(LicenseState? state, DateTimeOffset now) =>
        state is not null && now - state.LastValidatedUtc >= RevalidateAfter;

    /// <summary>A reply about a key from another store or product counts as no license.</summary>
    public static bool IsOurs(LicenseResponse response, long storeId, long productId) =>
        storeId != 0 && response.StoreId == storeId && response.ProductId == productId;

    /// <summary>
    /// The state after a validate call: unchanged when the server couldn't be reached,
    /// refreshed when the key is still good, and null (back to Free) when it was refunded,
    /// disabled, expired or deactivated from the dashboard.
    /// </summary>
    public static LicenseState? Apply(LicenseState state, LicenseResponse? response, DateTimeOffset now, long storeId, long productId)
    {
        if (response is null) return state;
        if (!response.Ok || !IsOurs(response, storeId, productId) || response.Status is not ("active" or null)) return null;
        return state with
        {
            Status = response.Status ?? state.Status,
            CustomerEmail = response.CustomerEmail ?? state.CustomerEmail,
            LastValidatedUtc = now,
        };
    }
}

/// <summary>Holds this device's license and talks to Lemon Squeezy about it; shared by the app and the CLI.</summary>
public sealed class LicenseManager
{
    private readonly string? _path;
    private readonly LicenseClient _client;
    private readonly long _storeId;
    private readonly long _productId;

    public LicenseState? State { get; private set; }

    public LicenseManager(string? path = null, LicenseClient? client = null, long storeId = License.StoreId, long productId = License.ProductId)
    {
        _path = path;
        _client = client ?? new LicenseClient();
        _storeId = storeId;
        _productId = productId;
        State = LicenseState.Load(path);
    }

    public bool IsPro(DateTimeOffset? now = null) => License.IsPro(State, now ?? DateTimeOffset.UtcNow);

    /// <summary>Activates the key on this device. Returns null on success, or a message to show.</summary>
    public async Task<string?> ActivateAsync(string key, CancellationToken ct = default)
    {
        key = key.Trim();
        if (key.Length == 0) return "Enter your license key.";
        if (_storeId == 0) return "Licensing isn't set up in this build.";

        var r = await _client.ActivateAsync(key, Environment.MachineName, ct);
        if (r is null) return "Couldn't reach the license server. Check your connection and try again.";
        if (!r.Ok) return r.Error ?? "This key couldn't be activated.";
        if (r.InstanceId is null) return "The license server gave an unexpected answer. Try again.";
        if (!License.IsOurs(r, _storeId, _productId))
        {
            // Give the seat back on the product it belongs to.
            await _client.DeactivateAsync(key, r.InstanceId, ct);
            return "This key isn't for Claude Mirror Pro.";
        }

        var now = DateTimeOffset.UtcNow;
        State = new LicenseState
        {
            Key = key,
            InstanceId = r.InstanceId,
            Status = r.Status ?? "active",
            CustomerEmail = r.CustomerEmail,
            ActivatedUtc = now,
            LastValidatedUtc = now,
        };
        State.Save(_path);
        return null;
    }

    /// <summary>Re-checks the key with Lemon Squeezy when the last check is a week old; offline leaves it as is.</summary>
    public async Task RevalidateIfDueAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (State is not { } state || !License.NeedsRevalidation(state, now)) return;

        var r = await _client.ValidateAsync(state.Key, state.InstanceId, ct);
        var next = License.Apply(state, r, now, _storeId, _productId);
        if (next == state) return;
        State = next;
        if (next is null) LicenseState.Delete(_path);
        else next.Save(_path);
    }

    /// <summary>Frees this device's seat and forgets the key, even if the server can't be reached.</summary>
    public async Task DeactivateAsync(CancellationToken ct = default)
    {
        if (State is { } state) await _client.DeactivateAsync(state.Key, state.InstanceId, ct);
        State = null;
        LicenseState.Delete(_path);
    }
}
