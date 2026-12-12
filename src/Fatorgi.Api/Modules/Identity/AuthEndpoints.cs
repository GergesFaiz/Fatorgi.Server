using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Identity;

public sealed record SignUpRequest(string? Email, string? Name);
public sealed record VerifyRequest(string? Email, string? Code);
public sealed record SignInRequest(string? Email, string? Password);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record PasswordRequest(string? Password);
public sealed record ResetRequest(string? Email);
public sealed record ResetConfirmRequest(string? Email, string? Code, string? Password);
public sealed record StatusResponse(string Status);
public sealed record ProfileResponse(Guid ShopId, string ShopName, string Role, string DisplayName, bool IsStaff);

public static class AuthEndpoints
{
    public const string RateLimitPolicy = "auth";

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth").WithTags("Auth").RequireRateLimiting(RateLimitPolicy);

        // Starts an owner account: emails a code. The password is set after the code proves the mailbox.
        auth.MapPost("/sign-up", async (SignUpRequest body, FatorgiDb db, UserManager<AppUser> users,
            AccessControl access, CodeService codes, TimeProvider clock, CancellationToken ct) =>
        {
            var email = Rules.NormalizeEmail(body.Email);
            var name = (body.Name ?? "").Trim();
            if (name.Length > 100) name = name[..100];
            if (!Rules.IsEmail(email)) return ApiError.BadRequest("invalid_email");
            if (name.Length < 1) return ApiError.BadRequest("invalid_name");
            if (!await access.EmailAllowedAsync(email, ct)) return ApiError.Forbidden("email_not_allowed");

            var user = await users.FindByEmailAsync(email);
            if (user is not null && await db.ShopMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == user.Id, ct))
            {
                return ApiError.Conflict("user_already_exists");
            }
            if (user is null)
            {
                user = new AppUser
                {
                    Id = Guid.NewGuid(),
                    UserName = email,
                    Email = email,
                    DisplayName = name,
                    CreatedAt = clock.GetUtcNow(),
                    LockoutEnabled = true,
                };
                var created = await users.CreateAsync(user);
                if (!created.Succeeded) return ApiError.Conflict("user_already_exists");
                await access.RememberEmailAsync(email, "self sign-up", ct);
            }
            return await codes.SendAsync(email, ct) == CodeResult.Sent
                ? Results.Ok(new { status = "code_sent" })
                : ApiError.TooMany();
        });

        // Proves the mailbox with the emailed code and signs in (used to finish sign-up).
        auth.MapPost("/verify", async (VerifyRequest body, UserManager<AppUser> users, CodeService codes,
            TokenService tokens, TimeProvider clock, CancellationToken ct) =>
        {
            var email = Rules.NormalizeEmail(body.Email);
            var user = await users.FindByEmailAsync(email);
            if (user is null || user.DeletedAt is not null) return ApiError.BadRequest("invalid_code");
            if (!await codes.VerifyAsync(email, (body.Code ?? "").Trim(), ct)) return ApiError.BadRequest("invalid_code");
            if (user.IsBanned(clock.GetUtcNow())) return ApiError.Forbidden(AccountStatus.Banned);
            user.EmailConfirmed = true;
            return Results.Ok(await tokens.IssueAsync(user, ct));
        });

        auth.MapPost("/sign-in", async (SignInRequest body, UserManager<AppUser> users, TokenService tokens,
            TimeProvider clock, CancellationToken ct) =>
        {
            var user = await users.FindByEmailAsync(Rules.NormalizeEmail(body.Email));
            if (user is null || user.DeletedAt is not null || string.IsNullOrEmpty(body.Password)
                || !await users.CheckPasswordAsync(user, body.Password))
            {
                return ApiError.BadRequest("invalid_credentials");
            }
            if (user.IsBanned(clock.GetUtcNow())) return ApiError.Forbidden(AccountStatus.Banned);
            return Results.Ok(await tokens.IssueAsync(user, ct));
        });

        auth.MapPost("/refresh", async (RefreshRequest body, TokenService tokens, CancellationToken ct) =>
            await tokens.RefreshAsync(body.RefreshToken ?? "", ct) switch
            {
                { Pair: { } pair } => Results.Ok(pair),
                { Banned: true } => ApiError.Forbidden(AccountStatus.Banned),
                _ => ApiError.Unauthorized("invalid_refresh_token"),
            });

        auth.MapPost("/sign-out", async (RefreshRequest body, TokenService tokens, CancellationToken ct) =>
        {
            await tokens.SignOutAsync(body.RefreshToken ?? "", ct);
            return Results.NoContent();
        });

        // Sets the password after sign-up, or changes it. Ends the other sessions.
        auth.MapPost("/password", async (PasswordRequest body, HttpContext http, UserManager<AppUser> users,
            TokenService tokens, CancellationToken ct) =>
        {
            if (!Rules.IsPassword(body.Password)) return ApiError.BadRequest("weak_password");
            var user = (await http.CallerAsync()).User!;
            await SetPasswordAsync(users, user, body.Password!);
            await tokens.RevokeAllAsync(user.Id, ct);
            return Results.Ok(await tokens.IssueAsync(user, ct));
        }).Requires(Need.Active);

        // Always answers code_sent, so it does not tell who has an account: also when a code went out less than a
        // minute ago, which only happens to a real account. That code still works.
        auth.MapPost("/password-reset", async (ResetRequest body, UserManager<AppUser> users, CodeService codes,
            CancellationToken ct) =>
        {
            var email = Rules.NormalizeEmail(body.Email);
            var user = await users.FindByEmailAsync(email);
            if (user is not null && user.DeletedAt is null) await codes.SendAsync(email, ct);
            return Results.Ok(new { status = "code_sent" });
        });

        auth.MapPost("/password-reset/confirm", async (ResetConfirmRequest body, UserManager<AppUser> users,
            CodeService codes, TokenService tokens, CancellationToken ct) =>
        {
            var email = Rules.NormalizeEmail(body.Email);
            if (!Rules.IsPassword(body.Password)) return ApiError.BadRequest("weak_password");
            var user = await users.FindByEmailAsync(email);
            if (user is null || user.DeletedAt is not null
                || !await codes.VerifyAsync(email, (body.Code ?? "").Trim(), ct))
            {
                return ApiError.BadRequest("invalid_code");
            }
            await SetPasswordAsync(users, user, body.Password!);
            await tokens.RevokeAllAsync(user.Id, ct);
            return Results.NoContent();
        });

        var me = app.MapGroup("/api/v1/me").WithTags("Auth");

        // Answers for banned and expired accounts too, so the app can sign them out with the right words.
        me.MapGet("/status", async (HttpContext http, CancellationToken ct) =>
            Results.Ok(new StatusResponse((await http.CallerAsync()).Status))).Requires(Need.SignedIn);

        me.MapGet("/profile", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync();
            return caller.Membership is { } m
                ? Results.Ok(new ProfileResponse(m.ShopId, m.ShopName, m.Role, m.DisplayName, caller.User!.StaffShopId is not null))
                : ApiError.NotFound("no_shop");
        }).Requires(Need.Active);
    }

    internal static async Task SetPasswordAsync(UserManager<AppUser> users, AppUser user, string password)
    {
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        user.EmailConfirmed = true;
        await users.UpdateSecurityStampAsync(user);
    }
}
