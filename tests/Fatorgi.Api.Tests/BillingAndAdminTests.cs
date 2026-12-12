using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Billing;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Tests;

public sealed class PaymobSignatureTests
{
    private const string PaymentId = "6f1c1d2e-3a4b-4c5d-8e9f-0a1b2c3d4e5f";

    // The same transaction as the old paymob_test.ts.
    public static JsonElement Txn(Action<Dictionary<string, object?>>? edit = null)
    {
        var t = new Dictionary<string, object?>
        {
            ["id"] = 192036465,
            ["pending"] = false,
            ["amount_cents"] = 15000,
            ["success"] = true,
            ["is_auth"] = false,
            ["is_capture"] = false,
            ["is_standalone_payment"] = true,
            ["is_voided"] = false,
            ["is_refunded"] = false,
            ["is_3d_secure"] = true,
            ["integration_id"] = 4097558,
            ["has_parent_transaction"] = false,
            ["order"] = new Dictionary<string, object> { ["id"] = 217503754, ["merchant_order_id"] = PaymentId },
            ["created_at"] = "2026-10-21T10:00:00.000000",
            ["currency"] = "EGP",
            ["source_data"] = new Dictionary<string, object> { ["pan"] = "2346", ["type"] = "card", ["sub_type"] = "MasterCard" },
            ["error_occured"] = false,
            ["owner"] = 302852,
        };
        edit?.Invoke(t);
        return JsonSerializer.SerializeToElement(t);
    }

    [Fact]
    public void Signs_the_fields_in_Paymobs_order() => Assert.Equal(
        "150002026-10-21T10:00:00.000000EGPfalsefalse1920364654097558true"
        + "falsefalsefalsetruefalse217503754302852false2346MasterCardcardtrue",
        PaymobSignature.Message(Txn()));

    [Fact]
    public void Accepts_its_own_signature_and_rejects_an_edited_one()
    {
        var hmac = PaymobSignature.Sign("secret", PaymobSignature.Message(Txn()));
        Assert.True(PaymobSignature.Verify("secret", Txn(), hmac));
        Assert.True(PaymobSignature.Verify("secret", Txn(), hmac.ToUpperInvariant()));
        Assert.False(PaymobSignature.Verify("other", Txn(), hmac));
        Assert.False(PaymobSignature.Verify("secret", Txn(t => t["amount_cents"] = 1), hmac));
        Assert.False(PaymobSignature.Verify("secret", Txn(), ""));
    }

    [Fact]
    public void Reads_our_payment_and_its_outcome()
    {
        Assert.Equal(new Settlement(Guid.Parse(PaymentId), "192036465", 15000, true), PaymobSignature.SettlementOf(Txn()));
        Assert.False(PaymobSignature.SettlementOf(Txn(t => t["pending"] = true))!.Success);
        Assert.False(PaymobSignature.SettlementOf(Txn(t => t["is_refunded"] = true))!.Success);
        Assert.False(PaymobSignature.SettlementOf(Txn(t => t["success"] = false))!.Success);
        Assert.Null(PaymobSignature.SettlementOf(Txn(t => t["order"] = new Dictionary<string, object> { ["id"] = 1, ["merchant_order_id"] = "x" })));
        Assert.Null(PaymobSignature.SettlementOf(Txn(t => t.Remove("order"))));
    }
}

public sealed class BillingAndAdminTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<Guid> PendingPaymentAsync(Guid shopId, long amount)
    {
        var id = Guid.NewGuid();
        await host.WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                Id = id, ShopId = shopId, PlanCode = "month", Days = 30, MaxDevices = 3,
                AmountPiasters = amount, CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private async Task<HttpResponseMessage> CallbackAsync(Guid paymentId, long amount)
    {
        var obj = PaymobSignatureTests.Txn(t =>
        {
            t["amount_cents"] = amount;
            t["order"] = new Dictionary<string, object> { ["id"] = 1, ["merchant_order_id"] = paymentId.ToString() };
        });
        var hmac = PaymobSignature.Sign(TestHost.HmacSecret, PaymobSignature.Message(obj));
        return await host.CreateClient().PostAsJsonAsync($"/api/v1/billing/paymob/webhook?hmac={hmac}", new { type = "TRANSACTION", obj });
    }

    [Fact]
    public async Task A_paid_callback_extends_the_subscription_once_however_often_it_arrives()
    {
        var (_, shopId, _) = await host.NewOwnerAsync();
        var before = await host.WithDbAsync(db => db.Shops.Where(s => s.Id == shopId).Select(s => s.SubscriptionEndsAt).FirstAsync());
        var paymentId = await PendingPaymentAsync(shopId, 15000);

        Assert.Equal(HttpStatusCode.OK, (await CallbackAsync(paymentId, 15000)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CallbackAsync(paymentId, 15000)).StatusCode);

        var shop = await host.WithDbAsync(db => db.Shops.FirstAsync(s => s.Id == shopId));
        Assert.Equal(before.AddDays(30), shop.SubscriptionEndsAt, TimeSpan.FromSeconds(5));
        Assert.Equal(3, shop.MaxDevices);
        var events = await host.WithDbAsync(db => db.SubscriptionEvents.IgnoreQueryFilters().CountAsync(e => e.ShopId == shopId));
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task A_wrong_amount_or_a_forged_signature_extends_nothing()
    {
        var (_, shopId, _) = await host.NewOwnerAsync();
        var paymentId = await PendingPaymentAsync(shopId, 15000);
        Assert.Equal(HttpStatusCode.OK, (await CallbackAsync(paymentId, 100)).StatusCode);
        var status = await host.WithDbAsync(db => db.Payments.IgnoreQueryFilters().Where(p => p.Id == paymentId).Select(p => p.Status).FirstAsync());
        Assert.Equal(PaymentStatus.Failed, status);

        var forged = await host.CreateClient().PostAsJsonAsync("/api/v1/billing/paymob/webhook?hmac=00",
            new { type = "TRANSACTION", obj = PaymobSignatureTests.Txn() });
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
    }

    private async Task<HttpClient> PlatformAdminAsync()
    {
        var (client, _, email) = await host.NewOwnerAsync();
        await host.WithDbAsync(async db =>
        {
            var id = await db.Users.Where(u => u.Email == email).Select(u => u.Id).FirstAsync();
            db.PlatformAdmins.Add(new PlatformAdmin { UserId = id, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        return client;
    }

    [Fact]
    public async Task Suspending_a_shop_locks_out_its_owner_and_staff_and_restoring_lets_them_back()
    {
        var admin = await PlatformAdminAsync();
        var (owner, shopId, _) = await host.NewOwnerAsync();
        var (cashier, _) = await host.NewStaffAsync(owner, "cashier");
        var device = await TestHost.ReadAsync(await owner.PostAsJsonAsync("/api/v1/devices", new { shop_id = shopId, name = "Till" }));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/admin/shops/{shopId}/suspended", new { suspended = true })).StatusCode);
        foreach (var c in new[] { owner, cashier })
        {
            var s = await TestHost.ReadAsync(await c.GetAsync("/api/v1/me/status"));
            Assert.Equal("banned", s.GetProperty("status").GetString());
        }
        var license = await cashier.PostAsJsonAsync("/api/v1/license", new { device_id = device.GetProperty("id").GetGuid() });
        Assert.Equal("device_unknown", await TestHost.ErrorAsync(license));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/admin/shops/{shopId}/suspended", new { suspended = false })).StatusCode);
        var back = await TestHost.ReadAsync(await cashier.GetAsync("/api/v1/me/status"));
        Assert.Equal("active", back.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Only_the_provider_reaches_the_admin_screen_and_can_extend_a_shop()
    {
        var (owner, shopId, _) = await host.NewOwnerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync("/api/v1/admin/shops")).StatusCode);

        var admin = await PlatformAdminAsync();
        var shops = await TestHost.ReadAsync(await admin.GetAsync("/api/v1/admin/shops"));
        Assert.Contains(shops.EnumerateArray(), s => s.GetProperty("id").GetGuid() == shopId);
        var extended = await TestHost.ReadAsync(await admin.PostAsJsonAsync($"/api/v1/admin/shops/{shopId}/extend", new { days = 30, note = "manual wallet" }));
        Assert.True(extended.GetProperty("ends_at").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddDays(32));

        // The extension ends the trial: the next license is not a trial.
        var me = await TestHost.ReadAsync(await admin.GetAsync("/api/v1/me/platform-admin"));
        Assert.True(me.GetProperty("is_admin").GetBoolean());
    }
}
