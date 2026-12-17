using System.Text.Json;
using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Shops;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fatorgi.Api.Modules.Billing;

public sealed record PlanDto(string Code, string NameAr, string NameEn, int Days, long PricePiasters, int MaxDevices, int Sort);
public sealed record PaymentOptionsDto(bool OnlineEnabled, string WalletNumber, string WhatsappNumber);
public sealed record StartPaymentRequest(string? PlanCode);
public sealed record StartedPayment(Guid PaymentId, string CheckoutUrl);

public static partial class BillingEndpoints
{
    public static void MapBilling(this IEndpointRouteBuilder app)
    {
        var billing = app.MapGroup("/api/v1/billing").WithTags("Billing");

        billing.MapGet("/plans", async (FatorgiDb db, CancellationToken ct) =>
            Results.Ok(await db.Plans.Where(p => p.Active).OrderBy(p => p.Sort)
                .Select(p => new PlanDto(p.Code, p.NameAr, p.NameEn, p.Days, p.PricePiasters, p.MaxDevices, p.Sort))
                .ToListAsync(ct)));

        billing.MapGet("/payment-options", async (FatorgiDb db, CancellationToken ct) =>
        {
            var o = await db.PaymentOptions.FirstOrDefaultAsync(ct) ?? new PaymentOptions();
            return Results.Ok(new PaymentOptionsDto(o.OnlineEnabled, o.WalletNumber, o.WhatsappNumber));
        });

        // Only the shop's owner pays, and only for a plan on sale. An expired shop can still pay.
        billing.MapPost("/payments", async (StartPaymentRequest body, HttpContext http, FatorgiDb db, PaymobClient paymob,
            IOptions<PaymobOptions> options, TimeProvider clock, CancellationToken ct) =>
        {
            // A server with no Paymob keys (a test server) takes manual payments only.
            if (!options.Value.Configured) return ApiError.Of("billing_not_configured", StatusCodes.Status503ServiceUnavailable);
            var caller = await http.CallerAsync();
            if (caller.Status is AccountStatus.Banned or AccountStatus.Deleted) return ApiError.Forbidden(caller.Status);
            var planCode = body.PlanCode ?? "";
            if (!PlanCode().IsMatch(planCode)) return ApiError.BadRequest();
            var shop = await db.Shops.FirstOrDefaultAsync(s => s.OwnerId == caller.UserId, ct);
            var plan = await db.Plans.FirstOrDefaultAsync(p => p.Code == planCode && p.Active, ct);
            if (shop is null || plan is null) return ApiError.Forbidden("not_allowed");

            var payment = new Payment
            {
                Id = Guid.NewGuid(),
                ShopId = shop.Id,
                PlanCode = plan.Code,
                Days = plan.Days,
                MaxDevices = plan.MaxDevices,
                AmountPiasters = plan.PricePiasters,
                CreatedBy = caller.UserId,
                CreatedAt = clock.GetUtcNow(),
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync(ct);

            var opened = await paymob.OpenAsync(
                new Checkout(payment.Id, payment.AmountPiasters, plan.NameEn, caller.User!.Email ?? "na@fatorgi.app"), ct);
            if (opened is null) return ApiError.Of("payment_unavailable", StatusCodes.Status502BadGateway);
            payment.PaymobIntentionId = opened.Reference;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new StartedPayment(payment.Id, opened.Url));
        }).Requires(Need.SignedIn);

        // Paymob's server callback. Trust comes only from the HMAC. Settling is idempotent, so
        // a 500 (Paymob retries later) is always safe.
        billing.MapPost("/paymob/webhook", async (HttpRequest request, FatorgiDb db, Subscriptions subscriptions,
            IOptions<PaymobOptions> options, CancellationToken ct) =>
        {
            JsonElement body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }
            if (body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("type", out var type) || type.GetString() != "TRANSACTION"
                || !body.TryGetProperty("obj", out var obj) || obj.ValueKind != JsonValueKind.Object)
            {
                return Results.Ok();
            }
            if (!PaymobSignature.Verify(options.Value.HmacSecret, obj, request.Query["hmac"].ToString()))
            {
                return Results.Unauthorized();
            }
            if (PaymobSignature.SettlementOf(obj) is not { } s) return Results.Ok();
            await SettleAsync(db, subscriptions, s, obj.GetRawText(), ct);
            return Results.Ok();
        }).ExcludeFromDescription();

        // The customer's browser coming back: a page telling them to return to the app.
        billing.MapGet("/paymob/webhook", (HttpRequest request) =>
            Results.Content(ResultPage(request.Query["success"] == "true"), "text/html; charset=utf-8"))
            .ExcludeFromDescription();
    }

    public static async Task<string> SettleAsync(FatorgiDb db, Subscriptions subscriptions, Settlement s, string raw, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Locks.TakeAsync(db, $"payment:{s.PaymentId}", ct);
        var pay = await db.Payments.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == s.PaymentId, ct);
        if (pay is null) return "unknown";
        if (pay.Status == PaymentStatus.Paid) return "already_paid";

        pay.SettledAt = DateTimeOffset.UtcNow;
        pay.Raw = raw;
        string result;
        if (!s.Success)
        {
            pay.Status = PaymentStatus.Failed;
            pay.PaymobTxnId ??= s.TxnId;
            result = "failed";
        }
        else if (s.AmountPiasters != pay.AmountPiasters)
        {
            pay.Status = PaymentStatus.Failed;
            result = "amount_mismatch";
        }
        else
        {
            pay.Status = PaymentStatus.Paid;
            pay.PaymobTxnId = s.TxnId;
            await subscriptions.ExtendAsync(pay.ShopId, pay.Days, $"paymob {pay.PlanCode} {s.TxnId}", null, ct);
            await db.Shops.Where(x => x.Id == pay.ShopId && x.MaxDevices < pay.MaxDevices)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.MaxDevices, pay.MaxDevices), ct);
            result = "paid";
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private static string ResultPage(bool ok) => $$"""
        <!doctype html><html lang="ar" dir="rtl"><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Fatorgi</title>
        <body style="font-family:system-ui;text-align:center;padding:48px 16px">
        <h2>{{(ok ? "تم الدفع بنجاح ✅" : "لم يتم الدفع")}}</h2>
        <p>{{(ok ? "ارجع لبرنامج فتورجي، اشتراكك هيتحدّث خلال دقيقة." : "ارجع للبرنامج وجرّب تاني أو اختار وسيلة دفع تانية.")}}</p>
        <p dir="ltr">{{(ok ? "Payment received. Go back to Fatorgi; your subscription updates within a minute." : "Payment did not go through. Go back to Fatorgi and try again.")}}</p></body></html>
        """;

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9_]{1,40}$")]
    private static partial System.Text.RegularExpressions.Regex PlanCode();
}
