using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Billing;
using Fatorgi.Api.Modules.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Admin;

public sealed record AdminShop(
    Guid Id, string Name, string? OwnerEmail, DateTimeOffset SubscriptionEndsAt, DateTimeOffset CreatedAt,
    int Devices, DateTimeOffset? LastSeenAt, string? BusinessType, int MaxDevices, bool Suspended,
    DateTimeOffset TrialEndsAt, int? TrialDocumentCap, bool TrialEnabled);
public sealed record AdminDevice(Guid Id, string Code, string Name, DateTimeOffset? LastSeenAt, DateTimeOffset? RevokedAt, DateTimeOffset CreatedAt);
public sealed record AdminAccount(Guid Id, string Email, string? ShopName, DateTimeOffset CreatedAt, DateTimeOffset? LastSignInAt, DateTimeOffset? BannedUntil, bool IsAdmin);
public sealed record AmAdmin(bool IsAdmin);
public sealed record RevokeRequest(bool Revoked);
public sealed record MaxDevicesRequest(int Max);
public sealed record SuspendRequest(bool Suspended);
public sealed record ExtendRequest(int Days, string? Note);
public sealed record ExtendResponse(DateTimeOffset EndsAt);
public sealed record TrialRequest(int Days, int? DocumentCap, bool Enabled);
public sealed record TrialEnabledRequest(bool Enabled);
public sealed record KindRequest(string? Kind);
public sealed record AccountBanRequest(bool Banned);

/// <summary>The provider's subscriptions screen. Every call here sees every shop.</summary>
public static class AdminEndpoints
{
    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/me/platform-admin", async (HttpContext http, CancellationToken ct) =>
            Results.Ok(new AmAdmin((await http.CallerAsync()).IsPlatformAdmin))).WithTags("Admin").Requires(Need.Active);

        var admin = app.MapGroup("/api/v1/admin").WithTags("Admin");
        admin.Requires(Need.PlatformAdmin);

        admin.MapGet("/shops", async (FatorgiDb db, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var devices = db.Devices.IgnoreQueryFilters();
            var rows = await (
                from s in db.Shops
                join u in db.Users on s.OwnerId equals u.Id into owners
                from u in owners.DefaultIfEmpty()
                orderby s.SubscriptionEndsAt
                select new
                {
                    s,
                    u.Email,
                    u.LockoutEnd,
                    Devices = devices.Count(d => d.ShopId == s.Id && d.RevokedAt == null),
                    LastSeen = devices.Where(d => d.ShopId == s.Id).Max(d => d.LastSeenAt),
                }).ToListAsync(ct);
            return Results.Ok(rows.Select(r => new AdminShop(
                r.s.Id, r.s.Name, r.Email, r.s.SubscriptionEndsAt, r.s.CreatedAt, r.Devices, r.LastSeen,
                r.s.BusinessType, r.s.MaxDevices, r.LockoutEnd is { } end && end > now,
                r.s.TrialEndsAt, r.s.TrialDocumentCap, r.s.TrialEnabled)));
        });

        admin.MapGet("/shops/{shopId:guid}/devices", async (Guid shopId, FatorgiDb db, CancellationToken ct) =>
            Results.Ok(await db.Devices.IgnoreQueryFilters().Where(d => d.ShopId == shopId).OrderBy(d => d.CreatedAt)
                .Select(d => new AdminDevice(d.Id, d.Code, d.Name, d.LastSeenAt, d.RevokedAt, d.CreatedAt))
                .ToListAsync(ct)));

        admin.MapPost("/devices/{deviceId:guid}/revoked", async (Guid deviceId, RevokeRequest body, FatorgiDb db,
            TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var n = await db.Devices.IgnoreQueryFilters().Where(d => d.Id == deviceId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, body.Revoked ? now : null), ct);
            return n == 1 ? Results.NoContent() : ApiError.NotFound("device_unknown");
        });

        admin.MapPost("/shops/{shopId:guid}/max-devices", async (Guid shopId, MaxDevicesRequest body, FatorgiDb db,
            CancellationToken ct) =>
        {
            if (body.Max is < 1 or > 50) return ApiError.BadRequest("out_of_range");
            var n = await db.Shops.Where(s => s.Id == shopId).ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxDevices, body.Max), ct);
            return n == 1 ? Results.NoContent() : ApiError.NotFound("shop_not_found");
        });

        // Switches the owner's email off: the owner and all staff are banned and signed out.
        admin.MapPost("/shops/{shopId:guid}/suspended", async (Guid shopId, SuspendRequest body, FatorgiDb db,
            AccessControl access, CancellationToken ct) =>
        {
            var owner = await (from s in db.Shops join u in db.Users on s.OwnerId equals u.Id
                               where s.Id == shopId select u).FirstOrDefaultAsync(ct);
            if (owner is null) return ApiError.NotFound("shop_not_found");
            if (string.IsNullOrEmpty(owner.Email)) return ApiError.BadRequest("owner_has_no_email");
            if (await db.PlatformAdmins.AnyAsync(a => a.UserId == owner.Id, ct)) return ApiError.Forbidden("cannot_change_admin");
            await access.SetEmailEnabledAsync(Rules.NormalizeEmail(owner.Email), !body.Suspended, "suspended from the admin screen", ct);
            return Results.NoContent();
        });

        admin.MapPost("/shops/{shopId:guid}/extend", async (Guid shopId, ExtendRequest body, HttpContext http,
            Subscriptions subscriptions, CancellationToken ct) =>
        {
            if (body.Days == 0 || Math.Abs(body.Days) > 3660) return ApiError.BadRequest("days_out_of_range");
            var by = (await http.CallerAsync()).UserId;
            var ends = await subscriptions.ExtendAsync(shopId, body.Days, body.Note ?? "", by, ct);
            return ends is { } e ? Results.Ok(new ExtendResponse(e)) : ApiError.NotFound("shop_not_found");
        });

        // Restarts the trial: ends [days] from now (never shortening a paid period), with an
        // optional document cap (null = the app's default) and the trial switched on or off.
        admin.MapPost("/shops/{shopId:guid}/trial", async (Guid shopId, TrialRequest body, HttpContext http,
            FatorgiDb db, TimeProvider clock, CancellationToken ct) =>
        {
            if (body.Days is < 0 or > 3660 || body.DocumentCap is <= 0) return ApiError.BadRequest("out_of_range");
            var shop = await db.Shops.FirstOrDefaultAsync(s => s.Id == shopId, ct);
            if (shop is null) return ApiError.NotFound("shop_not_found");
            var now = clock.GetUtcNow();
            var trial = now.AddDays(body.Days);
            shop.TrialEndsAt = trial;
            if (shop.SubscriptionEndsAt < trial) shop.SubscriptionEndsAt = trial;
            shop.TrialDocumentCap = body.DocumentCap;
            shop.TrialEnabled = body.Enabled;
            db.SubscriptionEvents.Add(new SubscriptionEvent
            {
                ShopId = shopId,
                Days = body.Days,
                EndsAt = shop.SubscriptionEndsAt,
                Note = $"trial set: {body.Days} days, cap {body.DocumentCap?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "default"}, enabled {body.Enabled}",
                CreatedBy = (await http.CallerAsync()).UserId,
                CreatedAt = now,
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new ExtendResponse(trial));
        });

        admin.MapPost("/shops/{shopId:guid}/trial-enabled", async (Guid shopId, TrialEnabledRequest body, FatorgiDb db,
            CancellationToken ct) =>
        {
            var n = await db.Shops.Where(s => s.Id == shopId).ExecuteUpdateAsync(s => s.SetProperty(x => x.TrialEnabled, body.Enabled), ct);
            return n == 1 ? Results.NoContent() : ApiError.NotFound("shop_not_found");
        });

        admin.MapPost("/shops/{shopId:guid}/kind", async (Guid shopId, KindRequest body, FatorgiDb db,
            TimeProvider clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Kind) || body.Kind.Length > 40) return ApiError.BadRequest("invalid_kind");
            var now = clock.GetUtcNow();
            var n = await db.Shops.Where(s => s.Id == shopId).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.BusinessType, body.Kind)
                .SetProperty(x => x.BusinessTypeAt, now), ct);
            return n == 1 ? Results.NoContent() : ApiError.NotFound("shop_not_found");
        });

        admin.MapGet("/accounts", async (FatorgiDb db, CancellationToken ct) =>
        {
            var admins = db.PlatformAdmins.Select(a => a.UserId);
            var rows = await (
                from u in db.Users
                join s in db.Shops on u.Id equals s.OwnerId into owned
                from s in owned.DefaultIfEmpty()
                where u.DeletedAt == null
                orderby u.CreatedAt descending
                select new AdminAccount(u.Id, u.Email ?? "", s.Name, u.CreatedAt, u.LastSignInAt, u.LockoutEnd, admins.Contains(u.Id)))
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        admin.MapPost("/accounts/{userId:guid}/banned", async (Guid userId, AccountBanRequest body, HttpContext http,
            FatorgiDb db, AccessControl access, CancellationToken ct) =>
        {
            var problem = await GuardAsync(http, db, userId, ct);
            if (problem is not null) return problem;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null) return ApiError.NotFound("account_not_found");
            await access.SetBannedAsync(user, body.Banned, body.Banned ? "admin" : null, ct);
            return Results.NoContent();
        });

        admin.MapDelete("/accounts/{userId:guid}", async (Guid userId, HttpContext http, FatorgiDb db,
            CancellationToken ct) =>
        {
            var problem = await GuardAsync(http, db, userId, ct);
            if (problem is not null) return problem;
            if (await db.Shops.AnyAsync(s => s.OwnerId == userId, ct)) return ApiError.Conflict("owns_a_shop");
            var n = await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync(ct);
            return n == 1 ? Results.NoContent() : ApiError.NotFound("account_not_found");
        });
    }

    private static async Task<IResult?> GuardAsync(HttpContext http, FatorgiDb db, Guid userId, CancellationToken ct)
    {
        var caller = await http.CallerAsync();
        if (userId == caller.UserId || await db.PlatformAdmins.AnyAsync(a => a.UserId == userId, ct))
        {
            return ApiError.Forbidden("cannot_change_admin");
        }
        return null;
    }
}
