using System.Net;
using System.Net.Http.Json;

namespace Fatorgi.Api.Tests;

public sealed class StaffTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task The_owner_adds_an_admin_and_the_admin_adds_a_cashier()
    {
        var (owner, shopId, _) = await host.NewOwnerAsync();
        var (admin, _) = await host.NewStaffAsync(owner, "admin");
        var (cashier, _) = await host.NewStaffAsync(admin, "cashier");

        var profile = await TestHost.ReadAsync(await cashier.GetAsync("/api/v1/me/profile"));
        Assert.Equal(shopId, profile.GetProperty("shop_id").GetGuid());
        Assert.Equal("cashier", profile.GetProperty("role").GetString());
        Assert.True(profile.GetProperty("is_staff").GetBoolean());

        var staff = await TestHost.ReadAsync(await owner.GetAsync("/api/v1/staff"));
        Assert.Equal(["owner", "admin", "cashier"], staff.EnumerateArray().Select(s => s.GetProperty("role").GetString()));
    }

    [Fact]
    public async Task A_cashier_manages_nobody_and_an_admin_cannot_add_admins()
    {
        var (owner, _, _) = await host.NewOwnerAsync();
        var (admin, _) = await host.NewStaffAsync(owner, "admin");
        var (cashier, _) = await host.NewStaffAsync(owner, "cashier");

        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("/api/v1/staff")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("/api/v1/staff",
            new { email = "x@example.com", name = "x", role = "cashier" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/v1/staff",
            new { email = "y@example.com", name = "y", role = "admin" })).StatusCode);
        // Staff cannot open shops of their own.
        var shop = await cashier.PostAsJsonAsync("/api/v1/shops", new { name = "mine" });
        Assert.Equal("staff_cannot_create_shop", await TestHost.ErrorAsync(shop));
    }

    [Fact]
    public async Task Only_the_owner_bans_an_admin_and_a_ban_signs_the_cashier_out_at_once()
    {
        var (owner, _, _) = await host.NewOwnerAsync();
        var (admin, adminId) = await host.NewStaffAsync(owner, "admin");
        var (cashier, cashierId) = await host.NewStaffAsync(owner, "cashier");

        var adminBansAdmin = await admin.PostAsJsonAsync($"/api/v1/staff/{adminId}/ban", new { banned = true });
        Assert.Equal("cannot_change_self", await TestHost.ErrorAsync(adminBansAdmin));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/staff/{cashierId}/ban", new { banned = true })).StatusCode);

        // Same access token, refused right away.
        var status = await TestHost.ReadAsync(await cashier.GetAsync("/api/v1/me/status"));
        Assert.Equal("banned", status.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("/api/v1/me/profile")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/staff/{cashierId}")).StatusCode);
        var staff = await TestHost.ReadAsync(await owner.GetAsync("/api/v1/staff"));
        Assert.DoesNotContain(staff.EnumerateArray(), s => s.GetProperty("user_id").GetGuid() == cashierId);
    }

    [Fact]
    public async Task Another_shop_cannot_confirm_or_steal_an_invite()
    {
        var (ownerA, _, _) = await host.NewOwnerAsync();
        var (ownerB, _, _) = await host.NewOwnerAsync();
        const string email = "invited@example.com";
        (await ownerA.PostAsJsonAsync("/api/v1/staff", new { email, name = "N", role = "cashier" })).EnsureSuccessStatusCode();

        var steal = await ownerB.PostAsJsonAsync("/api/v1/staff", new { email, name = "N", role = "cashier" });
        Assert.Equal("user_already_exists", await TestHost.ErrorAsync(steal));
        var confirm = await ownerB.PostAsJsonAsync("/api/v1/staff/confirm",
            new { email, code = host.Email.Codes[email], password = "whatever-1" });
        Assert.Equal(HttpStatusCode.Forbidden, confirm.StatusCode);
    }
}
