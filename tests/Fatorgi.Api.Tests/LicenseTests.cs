using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Fatorgi.Api.Modules.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Crypto.Signers;

namespace Fatorgi.Api.Tests;

public sealed class LicenseTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<(HttpClient Owner, Guid ShopId, Guid DeviceId)> ShopWithDeviceAsync()
    {
        var (owner, shopId, _) = await host.NewOwnerAsync();
        var device = await TestHost.ReadAsync(await owner.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till" }));
        return (owner, shopId, device.GetProperty("id").GetGuid());
    }

    private JsonElement Verify(string token)
    {
        var parts = token.Split('.');
        var signer = new Ed25519Signer();
        signer.Init(false, host.LicensePublicKey);
        var message = Encoding.UTF8.GetBytes(parts[0]);
        signer.BlockUpdate(message, 0, message.Length);
        Assert.True(signer.VerifySignature(Base64UrlEncoder.DecodeBytes(parts[1])), "signature");
        return JsonDocument.Parse(Base64UrlEncoder.Decode(parts[0])).RootElement.Clone();
    }

    [Fact]
    public async Task A_device_gets_a_signed_trial_license()
    {
        var (owner, shopId, deviceId) = await ShopWithDeviceAsync();
        var body = await TestHost.ReadAsync(await owner.PostAsJsonAsync("/api/v1/license", new { device_id = deviceId }));
        var payload = Verify(body.GetProperty("token").GetString()!);

        Assert.Equal(1, payload.GetProperty("v").GetInt32());
        Assert.Equal(shopId, payload.GetProperty("shop").GetGuid());
        Assert.Equal(deviceId, payload.GetProperty("device").GetGuid());
        Assert.True(payload.GetProperty("trial").GetBoolean());
        Assert.True(payload.GetProperty("trial_enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("trial_document_cap").ValueKind);
        Assert.EndsWith("Z", payload.GetProperty("issued").GetString(), StringComparison.Ordinal);
        // Three days left plus three of grace: the check-in date is the end of the grace, not two weeks.
        var ends = payload.GetProperty("ends").GetDateTimeOffset();
        Assert.Equal(ends.AddDays(3), payload.GetProperty("check_in_by").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_revoked_device_is_refused()
    {
        var (owner, _, deviceId) = await ShopWithDeviceAsync();
        await host.WithDbAsync(db => db.Devices.IgnoreQueryFilters().Where(d => d.Id == deviceId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, DateTimeOffset.UtcNow)));
        var response = await owner.PostAsJsonAsync("/api/v1/license", new { device_id = deviceId });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("device_revoked", await TestHost.ErrorAsync(response));
    }

    [Fact]
    public async Task Within_the_grace_a_device_still_gets_a_license_and_after_it_does_not()
    {
        var (owner, shopId, deviceId) = await ShopWithDeviceAsync();
        await SetEndAsync(shopId, DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/v1/license", new { device_id = deviceId })).StatusCode);

        await SetEndAsync(shopId, DateTimeOffset.UtcNow.AddDays(-4));
        var response = await owner.PostAsJsonAsync("/api/v1/license", new { device_id = deviceId });
        Assert.Equal("device_unknown", await TestHost.ErrorAsync(response));
    }

    private Task SetEndAsync(Guid shopId, DateTimeOffset end) => host.WithDbAsync(db =>
        db.Shops.Where(s => s.Id == shopId).ExecuteUpdateAsync(s => s.SetProperty(x => x.SubscriptionEndsAt, end)));

    [Fact]
    public void A_far_future_subscription_checks_in_every_14_days()
    {
        var issued = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(issued.AddDays(14), LicenseRules.CheckInBy(issued, issued.AddDays(365)));
        Assert.Equal(issued.AddDays(-7), LicenseRules.CheckInBy(issued, issued.AddDays(-10)));
    }

    [Fact]
    public void A_paid_extension_is_not_a_trial()
    {
        var trialEnds = DateTimeOffset.UtcNow;
        Assert.True(LicenseRules.IsTrial(trialEnds, trialEnds));
        Assert.False(LicenseRules.IsTrial(trialEnds.AddDays(30), trialEnds));
    }
}
