using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Shops;

public sealed record StaffMember(Guid UserId, string Email, string DisplayName, string Role, bool Banned, DateTimeOffset CreatedAt);
public sealed record InviteStaffRequest(string? Email, string? Name, string? Role);
public sealed record ConfirmStaffRequest(string? Email, string? Code, string? Password);
public sealed record ConfirmedStaff(Guid UserId, string Role);
public sealed record BanRequest(bool Banned);

/// <summary>
/// Owners add admins and cashiers; admins add cashiers. An invite emails a code to the new
/// address; the employee types it and their own password on the manager's device (confirm).
/// </summary>
public static class StaffEndpoints
{
    private static readonly string[] AssignableRoles = [ShopRoles.Cashier, ShopRoles.Admin];

    public static void MapStaff(this IEndpointRouteBuilder app)
    {
        var staff = app.MapGroup("/api/v1/staff").WithTags("Staff");

        staff.MapGet("/", async (HttpContext http, FatorgiDb db, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var rows = await (
                from m in db.ShopMembers
                join u in db.Users on m.UserId equals u.Id
                where u.DeletedAt == null
                orderby m.CreatedAt
                select new { m, u }).ToListAsync(ct);
            return Results.Ok(rows.Select(r => new StaffMember(
                r.u.Id,
                r.u.Email ?? "",
                !string.IsNullOrEmpty(r.m.DisplayName) ? r.m.DisplayName
                    : !string.IsNullOrEmpty(r.u.DisplayName) ? r.u.DisplayName
                    : (r.u.Email ?? "").Split('@')[0],
                ShopRoles.Normalize(r.m.Role),
                r.u.IsBanned(now),
                r.m.CreatedAt)));
        }).Requires(Need.Manager);

        staff.MapPost("/", async (InviteStaffRequest body, HttpContext http, FatorgiDb db, UserManager<AppUser> users,
            CodeService codes, TimeProvider clock, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync();
            var shop = caller.Membership!;
            var email = Rules.NormalizeEmail(body.Email);
            var name = (body.Name ?? "").Trim();
            var role = body.Role ?? "";
            if (!Rules.IsEmail(email)) return ApiError.BadRequest("invalid_email");
            if (name.Length is < 1 or > 100) return ApiError.BadRequest("invalid_name");
            if (!AssignableRoles.Contains(role)) return ApiError.BadRequest("invalid_role");
            if (role == ShopRoles.Admin && shop.Role != ShopRoles.Owner) return ApiError.Forbidden();

            var user = await users.FindByEmailAsync(email);
            if (user is not null)
            {
                var complete = await db.ShopMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == user.Id, ct);
                // Finished accounts, unfinished owner sign-ups and invites from another shop stay theirs.
                if (complete || user.StaffShopId != shop.ShopId) return ApiError.Conflict("user_already_exists");
                user.DisplayName = name;
                user.StaffRole = role;
                await users.UpdateAsync(user);
            }
            else
            {
                user = new AppUser
                {
                    Id = Guid.NewGuid(),
                    UserName = email,
                    Email = email,
                    DisplayName = name,
                    StaffShopId = shop.ShopId,
                    StaffRole = role,
                    CreatedAt = clock.GetUtcNow(),
                    LockoutEnabled = true,
                };
                if (!(await users.CreateAsync(user)).Succeeded) return ApiError.Conflict("user_already_exists");
            }
            return await codes.SendAsync(email, ct) == CodeResult.Sent
                ? Results.Ok(new { status = "code_sent" })
                : ApiError.TooMany();
        }).Requires(Need.Manager);

        staff.MapPost("/confirm", async (ConfirmStaffRequest body, HttpContext http, FatorgiDb db,
            UserManager<AppUser> users, CodeService codes, TimeProvider clock, CancellationToken ct) =>
        {
            var shop = (await http.CallerAsync()).Membership!;
            var email = Rules.NormalizeEmail(body.Email);
            var code = (body.Code ?? "").Trim();
            if (!Rules.IsEmail(email)) return ApiError.BadRequest("invalid_email");
            if (code.Length is < 6 or > 10 || !code.All(char.IsAsciiDigit)) return ApiError.BadRequest("invalid_code");
            if (!Rules.IsPassword(body.Password)) return ApiError.BadRequest("weak_password");

            var user = await users.FindByEmailAsync(email);
            if (user?.StaffShopId is null) return ApiError.BadRequest("invalid_code");
            if (await db.ShopMembers.IgnoreQueryFilters().AnyAsync(m => m.UserId == user.Id, ct))
            {
                return ApiError.Conflict("user_already_exists");
            }
            if (user.StaffShopId != shop.ShopId) return ApiError.Forbidden();
            var role = user.StaffRole ?? ShopRoles.Cashier;
            if (role == ShopRoles.Admin && shop.Role != ShopRoles.Owner) return ApiError.Forbidden();
            if (!await codes.VerifyAsync(email, code, ct)) return ApiError.BadRequest("invalid_code");

            await AuthEndpoints.SetPasswordAsync(users, user, body.Password!);
            db.ShopMembers.Add(new ShopMember
            {
                ShopId = shop.ShopId,
                UserId = user.Id,
                Role = role,
                DisplayName = user.DisplayName,
                CreatedAt = clock.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/staff/{user.Id}", new ConfirmedStaff(user.Id, role));
        }).Requires(Need.Manager);

        staff.MapPost("/{userId:guid}/ban", async (Guid userId, BanRequest body, HttpContext http, FatorgiDb db,
            AccessControl access, CancellationToken ct) =>
        {
            var (target, problem) = await TargetAsync(http, db, userId, ct);
            if (problem is not null) return problem;
            await access.SetBannedAsync(target!, body.Banned, body.Banned ? "shop" : null, ct);
            return Results.NoContent();
        }).Requires(Need.Manager);

        staff.MapDelete("/{userId:guid}", async (Guid userId, HttpContext http, FatorgiDb db,
            TokenService tokens, CancellationToken ct) =>
        {
            var (target, problem) = await TargetAsync(http, db, userId, ct);
            if (problem is not null) return problem;
            var shopId = (await http.CallerAsync()).Membership!.ShopId;
            await db.ShopMembers.Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);
            await tokens.RevokeAllAsync(userId, ct);
            // The account goes too when this shop made it.
            if (target!.StaffShopId == shopId) db.Users.Remove(target);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Requires(Need.Manager);
    }

    // Nobody changes themselves or the owner; only the owner manages admins.
    private static async Task<(AppUser?, IResult?)> TargetAsync(HttpContext http, FatorgiDb db, Guid userId, CancellationToken ct)
    {
        var caller = await http.CallerAsync();
        if (userId == caller.UserId) return (null, ApiError.Forbidden("cannot_change_self"));
        var member = await db.ShopMembers.AsNoTracking().FirstOrDefaultAsync(m => m.UserId == userId, ct);
        if (member is null) return (null, ApiError.NotFound("account_not_found"));
        var role = ShopRoles.Normalize(member.Role);
        if (role == ShopRoles.Owner) return (null, ApiError.Forbidden("cannot_change_owner"));
        if (role == ShopRoles.Admin && caller.Membership!.Role != ShopRoles.Owner)
        {
            return (null, ApiError.Forbidden("only_owner_manages_admins"));
        }
        return (await db.Users.FirstAsync(u => u.Id == userId, ct), null);
    }
}
