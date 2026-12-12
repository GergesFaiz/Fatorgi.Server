using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Fatorgi.Api.Modules.Licensing;

public sealed class LicenseOptions
{
    public const string Section = "License";

    /// <summary>Base64 PKCS#8 Ed25519 key: the same LICENSE_PRIVATE_KEY the Supabase function used, so licenses already on devices keep verifying.</summary>
    public string PrivateKey { get; set; } = "";
}

/// <summary>The license a device keeps offline. Field names and meaning match the app's license.dart.</summary>
public sealed record LicensePayload(
    Guid Shop,
    Guid Device,
    DateTimeOffset Ends,
    DateTimeOffset Issued,
    DateTimeOffset CheckInBy,
    bool Trial,
    int? TrialDocumentCap,
    bool TrialEnabled);

public static class LicenseRules
{
    /// <summary>How long a license lasts without checking in again.</summary>
    public static readonly TimeSpan CheckIn = TimeSpan.FromDays(14);

    /// <summary>Two weeks after issue, but never past the end of the subscription's grace.</summary>
    public static DateTimeOffset CheckInBy(DateTimeOffset issued, DateTimeOffset endsAt)
    {
        var fortnight = issued + CheckIn;
        var graceEnd = endsAt + Common.Rules.GracePeriod;
        return fortnight < graceEnd ? fortnight : graceEnd;
    }

    /// <summary>A paid or admin extension moves the end past the first trial end.</summary>
    public static bool IsTrial(DateTimeOffset endsAt, DateTimeOffset trialEndsAt) => endsAt <= trialEndsAt;
}

public sealed class LicenseSigner
{
    private readonly Ed25519PrivateKeyParameters _key;

    public LicenseSigner(IOptions<LicenseOptions> options)
    {
        var raw = options.Value.PrivateKey;
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("License:PrivateKey is not set.");
        _key = (Ed25519PrivateKeyParameters)PrivateKeyFactory.CreateKey(Convert.FromBase64String(raw));
    }

    public Ed25519PublicKeyParameters PublicKey => _key.GeneratePublicKey();

    /// <summary><c>base64url(json).base64url(signature over the first part)</c>, as before.</summary>
    public string Sign(LicensePayload p)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["shop"] = p.Shop,
            ["device"] = p.Device,
            ["ends"] = Iso(p.Ends),
            ["issued"] = Iso(p.Issued),
            ["check_in_by"] = Iso(p.CheckInBy),
            ["trial"] = p.Trial,
            ["trial_document_cap"] = p.TrialDocumentCap,
            ["trial_enabled"] = p.TrialEnabled,
        });
        var payloadText = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var signer = new Ed25519Signer();
        signer.Init(true, _key);
        var message = Encoding.UTF8.GetBytes(payloadText);
        signer.BlockUpdate(message, 0, message.Length);
        return $"{payloadText}.{Base64UrlEncoder.Encode(signer.GenerateSignature())}";
    }

    // The same shape as JavaScript's toISOString, which the app already parses.
    private static string Iso(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
