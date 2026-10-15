namespace ClaudeMirror.Core.Tests;

public class LicenseTests : FixtureBase
{
    private const long Store = 101;
    private const long Product = 202;
    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private static LicenseState Validated(TimeSpan ago, string status = "active") => new()
    {
        Key = "38B1460A-5104-4067-A91D-77B872934D51",
        InstanceId = "47596ad9-a811-4ebf-ac8a-03fc7b6d2a17",
        Status = status,
        ActivatedUtc = Now - ago,
        LastValidatedUtc = Now - ago,
    };

    private static LicenseResponse Reply(bool ok = true, string status = "active", long store = Store, long product = Product) =>
        new(ok, null, status, "47596ad9-a811-4ebf-ac8a-03fc7b6d2a17", "buyer@example.com", store, product);

    [Fact]
    public void NoLicenseIsFree()
    {
        Assert.False(License.IsPro(null, Now));
        Assert.False(License.NeedsRevalidation(null, Now));
    }

    [Fact]
    public void ALicenseCheckedSixDaysAgoIsProAndNotYetDue()
    {
        var state = Validated(TimeSpan.FromDays(6));
        Assert.True(License.IsPro(state, Now));
        Assert.False(License.NeedsRevalidation(state, Now));
    }

    [Fact]
    public void ALicenseCheckedEightDaysAgoIsStillProButDueForACheck()
    {
        var state = Validated(TimeSpan.FromDays(8));
        Assert.True(License.IsPro(state, Now));
        Assert.True(License.NeedsRevalidation(state, Now));
    }

    [Fact]
    public void ALicenseNotCheckedForThirtyOneDaysFallsBackToFree()
    {
        Assert.False(License.IsPro(Validated(TimeSpan.FromDays(31)), Now));
    }

    [Fact]
    public void ADisabledLicenseIsFree()
    {
        Assert.False(License.IsPro(Validated(TimeSpan.Zero, "disabled"), Now));
    }

    [Fact]
    public void UnreachableServerKeepsTheLicenseAsIs()
    {
        var state = Validated(TimeSpan.FromDays(8));
        Assert.Same(state, License.Apply(state, null, Now, Store, Product));
    }

    [Fact]
    public void ASuccessfulCheckRestartsTheClock()
    {
        var next = License.Apply(Validated(TimeSpan.FromDays(8)), Reply(), Now, Store, Product);
        Assert.NotNull(next);
        Assert.Equal(Now, next!.LastValidatedUtc);
        Assert.Equal("buyer@example.com", next.CustomerEmail);
    }

    [Theory]
    [InlineData(false, "active")]
    [InlineData(true, "disabled")]
    [InlineData(true, "expired")]
    public void ARejectedOrRevokedKeyGoesBackToFree(bool ok, string status)
    {
        Assert.Null(License.Apply(Validated(TimeSpan.FromDays(8)), Reply(ok, status), Now, Store, Product));
    }

    [Theory]
    [InlineData(999, Product)]
    [InlineData(Store, 999)]
    public void AKeyForAnotherStoreOrProductIsRejected(long store, long product)
    {
        Assert.False(License.IsOurs(Reply(store: store, product: product), Store, Product));
        Assert.Null(License.Apply(Validated(TimeSpan.FromDays(8)), Reply(store: store, product: product), Now, Store, Product));
    }

    [Fact]
    public void AnUnconfiguredBuildAcceptsNoKey()
    {
        Assert.False(License.IsOurs(Reply(store: 0, product: 0), 0, 0));
    }

    [Fact]
    public void ParsesAnActivateReply()
    {
        var r = LicenseClient.Parse("""
            {
              "activated": true,
              "error": null,
              "license_key": { "id": 1, "status": "active", "key": "38B1460A-5104-4067-A91D-77B872934D51", "activation_limit": 3, "activation_usage": 1 },
              "instance": { "id": "47596ad9-a811-4ebf-ac8a-03fc7b6d2a17", "name": "DESKTOP-1" },
              "meta": { "store_id": 101, "order_id": 2, "product_id": 202, "variant_id": 5, "customer_email": "buyer@example.com" }
            }
            """, "activated");

        Assert.NotNull(r);
        Assert.True(r!.Ok);
        Assert.Equal("active", r.Status);
        Assert.Equal("47596ad9-a811-4ebf-ac8a-03fc7b6d2a17", r.InstanceId);
        Assert.Equal("buyer@example.com", r.CustomerEmail);
        Assert.Equal(Store, r.StoreId);
        Assert.Equal(Product, r.ProductId);
    }

    [Fact]
    public void ParsesAnErrorReply()
    {
        var r = LicenseClient.Parse("""{ "activated": false, "error": "This license key has reached the activation limit.", "license_key": { "status": "active" }, "meta": { "store_id": 101, "product_id": 202 } }""", "activated");

        Assert.NotNull(r);
        Assert.False(r!.Ok);
        Assert.Equal("This license key has reached the activation limit.", r.Error);
        Assert.Null(r.InstanceId);
    }

    [Fact]
    public void ABodyThatIsNotJsonParsesAsNull()
    {
        Assert.Null(LicenseClient.Parse("<html>Bad gateway</html>", "valid"));
    }

    [Fact]
    public void LicenseSurvivesSaveAndLoadWithTheKeyEncrypted()
    {
        using var dir = TempDir();
        var path = Path.Combine(dir, "license.json");
        var state = Validated(TimeSpan.FromDays(2)) with { CustomerEmail = "buyer@example.com" };

        state.Save(path);

        Assert.DoesNotContain(state.Key, File.ReadAllText(path));
        Assert.Equal(state, LicenseState.Load(path));
    }

    [Fact]
    public void AMissingOrCorruptLicenseFileLoadsAsFree()
    {
        using var dir = TempDir();
        var path = Path.Combine(dir, "license.json");
        Assert.Null(LicenseState.Load(path));

        File.WriteAllText(path, """{ "Key": "not-encrypted", "InstanceId": "x" }""");
        Assert.Null(LicenseState.Load(path));

        File.WriteAllText(path, "{ nope");
        Assert.Null(LicenseState.Load(path));
    }
}
