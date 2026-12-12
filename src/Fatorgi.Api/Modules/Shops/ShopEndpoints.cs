using System.Text.Json;
using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Shops;

public sealed record ShopSummary(Guid Id, string Name, DateTimeOffset SubscriptionEndsAt);
public sealed record CreateShopRequest(string? Name, string? Fingerprint);
public sealed record CreatedShop(Guid Id);
public sealed record ShopProfile(
    string Name,
    string? BusinessType,
    DateTimeOffset? BusinessTypeAt,
    JsonElement? GramPrices,
    DateTimeOffset? GramPricesAt);
public sealed record ShopProfilePatch(
    string? Name,
    string? BusinessType,
    DateTimeOffset? BusinessTypeAt,
    JsonElement? GramPrices,
    DateTimeOffset? GramPricesAt);
public sealed record RegisterDeviceRequest(Guid ShopId, string? Name, string? Fingerprint);
public sealed record RegisteredDevice(Guid Id, string Code);
public sealed record SubscriptionResponse(DateTimeOffset EndsAt, DateTimeOffset ServerNow);

public static class ShopEndpoints
{
    public static void MapShops(this IEndpointRouteBuilder app)
    {
        var shops = app.MapGroup("/api/v1/shops").WithTags("Shops");

        shops.MapGet("/", async (HttpContext http, CancellationToken ct) =>
        {
            var m = (await http.CallerAsync()).Membership;
            return Results.Ok(m is null ? [] : new[] { new ShopSummary(m.ShopId, m.ShopName, m.SubscriptionEndsAt) });
        }).Requires(Need.Active);

        shops.MapPost("/", async (CreateShopRequest body, HttpContext http, FatorgiDb db, AccessControl access,
            TimeProvider clock, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync();
            var user = caller.User!;
            var name = (body.Name ?? "").Trim();
            if (name.Length is < 1 or > 150) return ApiError.BadRequest("invalid_name");
            if (user.StaffShopId is not null) return ApiError.Forbidden("staff_cannot_create_shop");
            if (!await access.EmailAllowedAsync(user.Email ?? "", ct)) return ApiError.Forbidden("email_not_allowed");
            if (body.Fingerprint is not null && !Rules.IsFingerprint(body.Fingerprint))
            {
                return ApiError.BadRequest("invalid_fingerprint");
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Locks.TakeAsync(db, $"create_shop:{user.Id}", ct);
            if (await db.Shops.AnyAsync(s => s.OwnerId == user.Id, ct)) return ApiError.Conflict("shop_exists");

            var now = clock.GetUtcNow();
            var usedTrial = false;
            if (body.Fingerprint is not null)
            {
                await Locks.TakeAsync(db, $"trial_device:{body.Fingerprint}", ct);
                usedTrial = await db.TrialDevices.AnyAsync(t => t.Fingerprint == body.Fingerprint, ct);
            }

            // A machine that already had a trial gets a shop that ended four days ago: the
            // support screen, not a second trial.
            var ends = usedTrial ? now.AddDays(-4) : now + Rules.TrialLength;
            var shop = new Shop
            {
                Id = Guid.NewGuid(),
                Name = name,
                OwnerId = user.Id,
                SubscriptionEndsAt = ends,
                TrialEndsAt = ends,
                CreatedAt = now,
            };
            db.Shops.Add(shop);
            db.ShopMembers.Add(new ShopMember { ShopId = shop.Id, UserId = user.Id, Role = ShopRoles.Owner, CreatedAt = now });
            if (body.Fingerprint is not null && !usedTrial)
            {
                db.TrialDevices.Add(new TrialDevice { Fingerprint = body.Fingerprint, ShopId = shop.Id, CreatedAt = now });
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/v1/shops/{shop.Id}", new CreatedShop(shop.Id));
        }).Requires(Need.Active);

        shops.MapGet("/current/profile", async (HttpContext http, FatorgiDb db, CancellationToken ct) =>
        {
            var shopId = (await http.CallerAsync()).Membership!.ShopId;
            var s = await db.Shops.FirstAsync(x => x.Id == shopId, ct);
            return Results.Ok(new ShopProfile(s.Name, s.BusinessType, s.BusinessTypeAt, ParseJson(s.GramPrices), s.GramPricesAt));
        }).Requires(Need.Member);

        // Only the owner shares the profile, as before. The kind of shop is set once; after that only the provider changes it.
        shops.MapPatch("/current/profile", async (ShopProfilePatch body, HttpContext http, FatorgiDb db, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync();
            var s = await db.Shops.FirstAsync(x => x.Id == caller.Membership!.ShopId, ct);
            if (body.Name is not null)
            {
                var name = body.Name.Trim();
                if (name.Length is < 1 or > 150) return ApiError.BadRequest("invalid_name");
                s.Name = name;
            }
            if (body.BusinessType is not null && body.BusinessType != s.BusinessType)
            {
                if (s.BusinessType is not null && !caller.IsPlatformAdmin) return ApiError.Forbidden("shop_kind_locked");
                s.BusinessType = body.BusinessType;
                s.BusinessTypeAt = body.BusinessTypeAt;
            }
            if (body.GramPrices is { } prices)
            {
                s.GramPrices = prices.GetRawText();
                s.GramPricesAt = body.GramPricesAt;
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Requires(Need.Owner);

        shops.MapGet("/current/subscription", async (HttpContext http, TimeProvider clock, CancellationToken ct) =>
            Results.Ok(new SubscriptionResponse((await http.CallerAsync()).Membership!.SubscriptionEndsAt, clock.GetUtcNow())))
            .Requires(Need.Member);

        var devices = app.MapGroup("/api/v1/devices").WithTags("Devices");

        // Registers this install with the shop. The same machine (fingerprint) gets its old device back.
        devices.MapPost("/", async (RegisterDeviceRequest body, HttpContext http, FatorgiDb db, TimeProvider clock,
            CancellationToken ct) =>
        {
            var shopId = (await http.CallerAsync()).Membership!.ShopId;
            if (body.ShopId != shopId) return ApiError.Forbidden("not_a_member");
            if (body.Fingerprint is not null && !Rules.IsFingerprint(body.Fingerprint))
            {
                return ApiError.BadRequest("invalid_fingerprint");
            }
            var name = (body.Name ?? "").Trim();
            if (name.Length > 100) name = name[..100];

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Locks.TakeAsync(db, $"devices:{shopId}", ct);
            if (body.Fingerprint is not null)
            {
                var known = await db.Devices.FirstOrDefaultAsync(d => d.Fingerprint == body.Fingerprint, ct);
                if (known is not null)
                {
                    if (name.Length > 0) known.Name = name;
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return Results.Ok(new RegisteredDevice(known.Id, known.Code));
                }
            }

            var max = await db.Shops.Where(s => s.Id == shopId).Select(s => s.MaxDevices).FirstAsync(ct);
            var codes = await db.Devices.Select(d => new { d.Code, d.RevokedAt }).ToListAsync(ct);
            if (codes.Count(c => c.RevokedAt is null) >= max) return ApiError.Conflict("device_limit");

            var device = new Device
            {
                Id = Guid.NewGuid(),
                ShopId = shopId,
                Code = DeviceCodes.LowestFree(codes.Select(c => c.Code).ToHashSet()),
                Name = name,
                Fingerprint = body.Fingerprint,
                CreatedAt = clock.GetUtcNow(),
            };
            db.Devices.Add(device);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new RegisteredDevice(device.Id, device.Code));
        }).Requires(Need.Member);

        devices.MapPost("/{id:guid}/seen", async (Guid id, FatorgiDb db, TimeProvider clock, CancellationToken ct) =>
        {
            var updated = await db.Devices.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, clock.GetUtcNow()), ct);
            return updated == 1 ? Results.NoContent() : ApiError.NotFound("device_unknown");
        }).Requires(Need.Member);
    }

    private static JsonElement? ParseJson(string? json) =>
        json is null ? null : JsonDocument.Parse(json).RootElement.Clone();
}

public static class DeviceCodes
{
    /// <summary>A, B, ... Z, then D27, D28, ...: the lowest code not taken. Codes go in bill numbers.</summary>
    public static string LowestFree(IReadOnlySet<string> taken)
    {
        for (var n = 0; ; n++)
        {
            var code = n < 26 ? ((char)('A' + n)).ToString() : $"D{n + 1}";
            if (!taken.Contains(code)) return code;
        }
    }
}

public static class Locks
{
    /// <summary>A transaction-scoped Postgres advisory lock, so two requests for the same key queue up.</summary>
    public static Task TakeAsync(FatorgiDb db, string key, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtext({key}))", ct);
}
