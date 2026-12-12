using System.Net;
using System.Net.Http.Json;
using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Tests;

public sealed class AuthTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task An_owner_signs_up_with_a_code_then_signs_in_with_their_password()
    {
        var (client, shopId, email) = await host.NewOwnerAsync();

        var profile = await TestHost.ReadAsync(await client.GetAsync("/api/v1/me/profile"));
        Assert.Equal(shopId, profile.GetProperty("shop_id").GetGuid());
        Assert.Equal("owner", profile.GetProperty("role").GetString());
        Assert.False(profile.GetProperty("is_staff").GetBoolean());

        var fresh = host.CreateClient();
        var wrong = await fresh.PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = "nope-nope" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("invalid_credentials", await TestHost.ErrorAsync(wrong));
        fresh.Authorize(await TestHost.ReadAsync(await fresh.PostAsJsonAsync("/api/v1/auth/sign-in",
            new { email = email.ToUpperInvariant(), password = "owner-password" })));
        var status = await TestHost.ReadAsync(await fresh.GetAsync("/api/v1/me/status"));
        Assert.Equal("active", status.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_finished_account_cannot_sign_up_again()
    {
        var (_, _, email) = await host.NewOwnerAsync();
        var again = await host.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-up", new { email, name = "x" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("user_already_exists", await TestHost.ErrorAsync(again));
    }

    [Fact]
    public async Task A_switched_off_email_cannot_sign_up()
    {
        await host.WithDbAsync(async db =>
        {
            db.AllowedEmails.Add(new AllowedEmail { Email = "blocked@example.com", Enabled = false });
            await db.SaveChangesAsync();
        });
        var response = await host.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-up", new { email = "Blocked@Example.com", name = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("email_not_allowed", await TestHost.ErrorAsync(response));
    }

    [Fact]
    public async Task A_wrong_code_is_refused_and_codes_stop_after_five_tries()
    {
        var client = host.CreateClient();
        const string email = "tries@example.com";
        (await client.PostAsJsonAsync("/api/v1/auth/sign-up", new { email, name = "T" })).EnsureSuccessStatusCode();
        var code = host.Email.Codes[email];
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
        {
            var r = await client.PostAsJsonAsync("/api/v1/auth/verify", new { email, code = wrong });
            Assert.Equal("invalid_code", await TestHost.ErrorAsync(r));
        }
        var right = await client.PostAsJsonAsync("/api/v1/auth/verify", new { email, code });
        Assert.Equal(HttpStatusCode.BadRequest, right.StatusCode);
    }

    [Fact]
    public async Task A_password_copied_from_Supabase_still_works_and_is_rehashed()
    {
        var id = Guid.NewGuid();
        await host.WithDbAsync(async db =>
        {
            db.Users.Add(new AppUser
            {
                Id = id,
                UserName = "old@example.com",
                NormalizedUserName = "OLD@EXAMPLE.COM",
                Email = "old@example.com",
                NormalizedEmail = "OLD@EXAMPLE.COM",
                EmailConfirmed = true,
                SecurityStamp = Guid.NewGuid().ToString(),
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("supabase-pass", 10),
            });
            await db.SaveChangesAsync();
        });

        var signIn = await host.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in",
            new { email = "old@example.com", password = "supabase-pass" });
        var tokens = await TestHost.ReadAsync(signIn);
        Assert.Equal(id, tokens.GetProperty("user_id").GetGuid());
        var hash = await host.WithDbAsync(db => db.Users.Where(u => u.Id == id).Select(u => u.PasswordHash).FirstAsync());
        Assert.False(hash!.StartsWith("$2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refresh_token_works_once_and_reusing_it_ends_the_session()
    {
        var (_, _, email) = await host.NewOwnerAsync();
        var client = host.CreateClient();
        var first = await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = "owner-password" }));
        var oldRefresh = first.GetProperty("refresh_token").GetString();

        var second = await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = oldRefresh }));
        var newRefresh = second.GetProperty("refresh_token").GetString();

        var reuse = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = oldRefresh });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        // The reuse ended the whole family, including the token handed out after it.
        var after = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = newRefresh });
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task A_refused_refresh_tells_a_ban_from_a_session_that_is_over()
    {
        var (_, _, email) = await host.NewOwnerAsync();
        var client = host.CreateClient();
        async Task<string?> SignInAsync() => (await TestHost.ReadAsync(await client.PostAsJsonAsync(
            "/api/v1/auth/sign-in", new { email, password = "owner-password" }))).GetProperty("refresh_token").GetString();
        async Task<string> RefusalAsync(string? token) => await TestHost.ErrorAsync(
            await client.PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = token }));

        var over = await SignInAsync();
        await client.PostAsJsonAsync("/api/v1/auth/sign-out", new { refresh_token = over });
        Assert.Equal("invalid_refresh_token", await RefusalAsync(over));

        var banned = await SignInAsync();
        await host.WithDbAsync(async db =>
        {
            var user = await db.Users.FirstAsync(u => u.Email == email);
            user.LockoutEnd = DateTimeOffset.UtcNow.AddYears(1);
            await db.SaveChangesAsync();
        });
        Assert.Equal("banned", await RefusalAsync(banned));
    }

    [Fact]
    public async Task Asking_for_a_password_reset_twice_never_tells_who_has_an_account()
    {
        var (_, _, email) = await host.NewOwnerAsync();
        var client = host.CreateClient();
        foreach (var address in new[] { email, "nobody@example.com" })
        {
            for (var i = 0; i < 2; i++)
            {
                var answer = await client.PostAsJsonAsync("/api/v1/auth/password-reset", new { email = address });
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                Assert.Equal("code_sent", (await TestHost.ReadAsync(answer)).GetProperty("status").GetString());
            }
        }
    }

    [Fact]
    public async Task Calls_without_a_token_are_refused()
    {
        var response = await host.CreateClient().GetAsync("/api/v1/me/profile");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
