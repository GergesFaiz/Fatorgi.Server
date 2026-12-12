using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Licensing;

public sealed record LicenseRequest(Guid DeviceId);
public sealed record LicenseResponse(string Token);

public static class LicenseEndpoints
{
    public static void MapLicensing(this IEndpointRouteBuilder app)
    {
        // A device the caller cannot see (another shop, a banned or expired shop, deleted) is
        // device_unknown, which the app treats like revoked: selling stops at the next check-in.
        app.MapPost("/api/v1/license", async (LicenseRequest body, HttpContext http, FatorgiDb db,
            LicenseSigner signer, TimeProvider clock, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync();
            if (caller.Membership is null) return ApiError.NotFound("device_unknown");
            var row = await (
                from d in db.Devices
                join shop in db.Shops on d.ShopId equals shop.Id
                where d.Id == body.DeviceId
                select new { d, shop }).FirstOrDefaultAsync(ct);
            if (row is null) return ApiError.NotFound("device_unknown");
            if (row.d.RevokedAt is not null) return ApiError.Forbidden("device_revoked");

            var now = clock.GetUtcNow();
            var s = row.shop;
            var token = signer.Sign(new LicensePayload(
                s.Id,
                row.d.Id,
                s.SubscriptionEndsAt,
                now,
                LicenseRules.CheckInBy(now, s.SubscriptionEndsAt),
                LicenseRules.IsTrial(s.SubscriptionEndsAt, s.TrialEndsAt),
                s.TrialDocumentCap,
                s.TrialEnabled));
            return Results.Ok(new LicenseResponse(token));
        }).WithTags("Licensing").Requires(Need.SignedIn);
    }
}
