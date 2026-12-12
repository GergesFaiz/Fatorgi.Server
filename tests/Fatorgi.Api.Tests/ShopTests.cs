using System.Net;
using System.Net.Http.Json;
using Fatorgi.Api.Modules.Shops;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Tests;

public sealed class ShopTests(TestHost host) : IClassFixture<TestHost>
{
    private static string Fingerprint() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task One_shop_per_account()
    {
        var (client, _, _) = await host.NewOwnerAsync();
        var second = await client.PostAsJsonAsync("/api/v1/shops", new { name = "Again" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("shop_exists", await TestHost.ErrorAsync(second));
    }

    [Fact]
    public async Task A_machine_gets_one_free_trial()
    {
        var fp = Fingerprint();
        var (first, firstShop, _) = await host.NewOwnerAsync(fp);
        var (second, secondShop, _) = await host.NewOwnerAsync(fp);

        var ends = await host.WithDbAsync(db => db.Shops.Where(s => s.Id == firstShop || s.Id == secondShop)
            .ToDictionaryAsync(s => s.Id, s => s.SubscriptionEndsAt));
        Assert.True(ends[firstShop] > DateTimeOffset.UtcNow.AddDays(2));
        Assert.True(ends[secondShop] < DateTimeOffset.UtcNow.AddDays(-3));
        // Past the grace, the second account is expired and its shop is closed to it.
        var status = await TestHost.ReadAsync(await second.GetAsync("/api/v1/me/status"));
        Assert.Equal("expired", status.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/v1/shops/current/profile")).StatusCode);
    }

    [Fact]
    public async Task Devices_get_codes_in_order_up_to_the_limit_and_a_machine_keeps_its_device()
    {
        var (client, shopId, _) = await host.NewOwnerAsync();
        var fp = Fingerprint();
        var a = await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till 1", fingerprint = fp }));
        var again = await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till 1b", fingerprint = fp }));
        var b = await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till 2" }));
        var c = await client.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till 3" });

        Assert.Equal("A", a.GetProperty("code").GetString());
        Assert.Equal(a.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        Assert.Equal("B", b.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, c.StatusCode);
        Assert.Equal("device_limit", await TestHost.ErrorAsync(c));
    }

    [Fact]
    public async Task A_shop_never_sees_another_shops_devices()
    {
        var (ownerA, shopA, _) = await host.NewOwnerAsync();
        var (ownerB, _, _) = await host.NewOwnerAsync();
        var device = await TestHost.ReadAsync(await ownerA.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopA, name = "A's till" }));
        var deviceId = device.GetProperty("id").GetGuid();

        var license = await ownerB.PostAsJsonAsync("/api/v1/license", new { device_id = deviceId });
        Assert.Equal(HttpStatusCode.NotFound, license.StatusCode);
        Assert.Equal("device_unknown", await TestHost.ErrorAsync(license));
        Assert.Equal(HttpStatusCode.NotFound, (await ownerB.PostAsync($"/api/v1/devices/{deviceId}/seen", null)).StatusCode);
        var register = await ownerB.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopA, name = "sneaky" });
        Assert.Equal(HttpStatusCode.Forbidden, register.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ownerA.PostAsync($"/api/v1/devices/{deviceId}/seen", null)).StatusCode);
    }

    [Fact]
    public async Task The_kind_of_shop_is_set_once_and_only_the_owner_shares_the_profile()
    {
        var (owner, _, _) = await host.NewOwnerAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PatchAsJsonAsync("/api/v1/shops/current/profile",
            new { business_type = "pharmacy", gram_prices = new { k21 = 3500 } })).StatusCode);
        var change = await owner.PatchAsJsonAsync("/api/v1/shops/current/profile", new { business_type = "gold" });
        Assert.Equal("shop_kind_locked", await TestHost.ErrorAsync(change));

        var (cashier, _) = await host.NewStaffAsync(owner, "cashier");
        var profile = await TestHost.ReadAsync(await cashier.GetAsync("/api/v1/shops/current/profile"));
        Assert.Equal("pharmacy", profile.GetProperty("business_type").GetString());
        Assert.Equal(3500, profile.GetProperty("gram_prices").GetProperty("k21").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PatchAsJsonAsync("/api/v1/shops/current/profile", new { name = "x" })).StatusCode);
    }

    [Theory]
    [InlineData(new string[0], "A")]
    [InlineData(new[] { "A", "B" }, "C")]
    [InlineData(new[] { "B" }, "A")]
    public void Device_codes_take_the_lowest_free_letter(string[] taken, string expected) =>
        Assert.Equal(expected, DeviceCodes.LowestFree(taken.ToHashSet()));

    [Fact]
    public void After_Z_codes_continue_as_D27()
    {
        var taken = Enumerable.Range(0, 26).Select(n => ((char)('A' + n)).ToString()).ToHashSet();
        Assert.Equal("D27", DeviceCodes.LowestFree(taken));
    }
}
