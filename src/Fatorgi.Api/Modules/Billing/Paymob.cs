using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Fatorgi.Api.Modules.Billing;

public sealed class PaymobOptions
{
    public const string Section = "Paymob";

    /// <summary>Unified Checkout (Intention API).</summary>
    public string SecretKey { get; set; } = "";
    public string PublicKey { get; set; } = "";

    /// <summary>Classic Accept iframe; used instead when IframeId is set.</summary>
    public string ApiKey { get; set; } = "";
    public string IframeId { get; set; } = "";

    /// <summary>Comma-separated: card, wallet, kiosk, ...</summary>
    public string IntegrationIds { get; set; } = "";

    public string HmacSecret { get; set; } = "";

    /// <summary>This server's public address, for Paymob's callbacks.</summary>
    public string PublicBaseUrl { get; set; } = "";

    public bool Configured =>
        (SecretKey.Length > 0 || (ApiKey.Length > 0 && IframeId.Length > 0)) && Integrations().Length > 0;

    public int[] Integrations() => IntegrationIds
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(s => int.TryParse(s, CultureInfo.InvariantCulture, out var n) ? n : 0)
        .Where(n => n > 0)
        .ToArray();
}

public sealed record Checkout(Guid PaymentId, long AmountPiasters, string PlanName, string Email);
public sealed record OpenedCheckout(string Url, string Reference);
public sealed record Settlement(Guid PaymentId, string TxnId, long AmountPiasters, bool Success);

/// <summary>Pure helpers, tested without a network (the same vectors as the old paymob_test.ts).</summary>
public static class PaymobSignature
{
    /// <summary>Paymob signs these transaction fields, concatenated in this order, with HMAC-SHA512.</summary>
    public static readonly string[] HmacFields =
    [
        "amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction", "id",
        "integration_id", "is_3d_secure", "is_auth", "is_capture", "is_refunded", "is_standalone_payment",
        "is_voided", "order.id", "owner", "pending", "source_data.pan", "source_data.sub_type",
        "source_data.type", "success",
    ];

    public static string Message(JsonElement obj) => string.Concat(HmacFields.Select(f => Text(Pick(obj, f))));

    public static string Sign(string secret, string message) =>
        Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(message)));

    public static bool Verify(string secret, JsonElement obj, string hmac) =>
        secret.Length > 0 && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Sign(secret, Message(obj))),
            Encoding.ASCII.GetBytes(hmac.ToLowerInvariant()));

    /// <summary>Our payment id comes back as the order's merchant_order_id. Null when the callback is not ours.</summary>
    public static Settlement? SettlementOf(JsonElement obj)
    {
        if (!Guid.TryParseExact(Text(Pick(obj, "order.merchant_order_id")), "D", out var paymentId)) return null;
        var amount = Pick(obj, "amount_cents") is { ValueKind: JsonValueKind.Number } a && a.TryGetInt64(out var n) ? n : 0;
        var success = IsTrue(Pick(obj, "success")) && !IsTrue(Pick(obj, "pending"))
            && !IsTrue(Pick(obj, "is_refunded")) && !IsTrue(Pick(obj, "is_voided"));
        return new Settlement(paymentId, Text(Pick(obj, "id")), amount, success);
    }

    private static bool IsTrue(JsonElement? e) => e is { ValueKind: JsonValueKind.True };

    private static JsonElement? Pick(JsonElement obj, string path)
    {
        JsonElement current = obj;
        foreach (var key in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current)) return null;
        }
        return current;
    }

    // JavaScript's String(value): what the old function signed against.
    private static string Text(JsonElement? e) => e switch
    {
        null => "",
        { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
        { ValueKind: JsonValueKind.True } => "true",
        { ValueKind: JsonValueKind.False } => "false",
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "",
        { } other => other.GetRawText(),
    };
}

public sealed class PaymobClient(HttpClient http, IOptions<PaymobOptions> options)
{
    private readonly PaymobOptions _o = options.Value;

    public string CallbackUrl => $"{_o.PublicBaseUrl.TrimEnd('/')}/api/v1/billing/paymob/webhook";

    /// <summary>The classic Accept iframe when one is set up; otherwise Unified Checkout.</summary>
    public Task<OpenedCheckout?> OpenAsync(Checkout c, CancellationToken ct) =>
        _o.IframeId.Length > 0 ? OpenIframeAsync(c, ct) : OpenIntentionAsync(c, ct);

    private async Task<OpenedCheckout?> OpenIntentionAsync(Checkout c, CancellationToken ct)
    {
        var intention = await PostAsync("/v1/intention/", new JsonObject
        {
            ["amount"] = c.AmountPiasters,
            ["currency"] = "EGP",
            ["payment_methods"] = new JsonArray(_o.Integrations().Select(i => (JsonNode)i).ToArray()),
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = $"Fatorgi {c.PlanName}",
                ["amount"] = c.AmountPiasters,
                ["quantity"] = 1,
            }),
            // Paymob requires billing data; the app does not collect addresses.
            ["billing_data"] = new JsonObject
            {
                ["first_name"] = "Fatorgi",
                ["last_name"] = "Customer",
                ["email"] = c.Email,
                ["phone_number"] = "NA",
            },
            ["special_reference"] = c.PaymentId.ToString(),
            ["notification_url"] = CallbackUrl,
            ["redirection_url"] = CallbackUrl,
        }, $"Token {_o.SecretKey}", ct);
        var secret = intention?["client_secret"]?.GetValue<string>();
        if (secret is null) return null;
        var url = $"https://accept.paymob.com/unifiedcheckout/?publicKey={Uri.EscapeDataString(_o.PublicKey)}"
            + $"&clientSecret={Uri.EscapeDataString(secret)}";
        return new OpenedCheckout(url, intention?["id"]?.ToString() ?? "");
    }

    private async Task<OpenedCheckout?> OpenIframeAsync(Checkout c, CancellationToken ct)
    {
        var token = (await PostAsync("/api/auth/tokens", new JsonObject { ["api_key"] = _o.ApiKey }, null, ct))?["token"]?.GetValue<string>();
        if (token is null) return null;
        var order = await PostAsync("/api/ecommerce/orders", new JsonObject
        {
            ["auth_token"] = token,
            ["delivery_needed"] = false,
            ["amount_cents"] = c.AmountPiasters,
            ["currency"] = "EGP",
            ["merchant_order_id"] = c.PaymentId.ToString(),
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = $"Fatorgi {c.PlanName}",
                ["amount_cents"] = c.AmountPiasters,
                ["quantity"] = 1,
            }),
        }, null, ct);
        var orderId = order?["id"]?.ToString();
        if (orderId is null) return null;
        var billing = new JsonObject { ["first_name"] = "Fatorgi", ["last_name"] = "Customer", ["email"] = c.Email, ["country"] = "EG" };
        foreach (var f in new[] { "phone_number", "apartment", "floor", "street", "building", "shipping_method", "postal_code", "city", "state" })
        {
            billing[f] = "NA";
        }
        var key = await PostAsync("/api/acceptance/payment_keys", new JsonObject
        {
            ["auth_token"] = token,
            ["amount_cents"] = c.AmountPiasters,
            ["expiration"] = 3600,
            ["order_id"] = orderId,
            ["currency"] = "EGP",
            ["integration_id"] = _o.Integrations().FirstOrDefault(),
            ["lock_order_when_paid"] = true,
            ["billing_data"] = billing,
        }, null, ct);
        var paymentToken = key?["token"]?.GetValue<string>();
        if (paymentToken is null) return null;
        var url = $"https://accept.paymob.com/api/acceptance/iframes/{Uri.EscapeDataString(_o.IframeId)}"
            + $"?payment_token={Uri.EscapeDataString(paymentToken)}";
        return new OpenedCheckout(url, orderId);
    }

    private async Task<JsonNode?> PostAsync(string path, JsonObject body, string? auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return null;
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonNode>(ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
