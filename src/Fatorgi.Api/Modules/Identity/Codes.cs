using System.Security.Cryptography;
using System.Text;
using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Identity;

public enum CodeResult
{
    Sent,
    RateLimited,
}

/// <summary>Six-digit codes emailed to prove an address: 10 minutes, 5 tries, one per minute.</summary>
public sealed class CodeService(FatorgiDb db, IEmailSender email, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(1);
    public const int MaxAttempts = 5;

    public async Task<CodeResult> SendAsync(string address, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var recent = await db.OneTimeCodes.AnyAsync(c => c.Email == address && c.CreatedAt > now - ResendAfter, ct);
        if (recent) return CodeResult.RateLimited;

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        // A new code replaces the old ones.
        await db.OneTimeCodes.Where(c => c.Email == address && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), ct);
        db.OneTimeCodes.Add(new OneTimeCode
        {
            Id = Guid.NewGuid(),
            Email = address,
            CodeHash = Hash(address, code),
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        });
        await db.SaveChangesAsync(ct);
        await email.SendCodeAsync(address, code, ct);
        return CodeResult.Sent;
    }

    /// <summary>True once per code. Wrong guesses count against the code.</summary>
    public async Task<bool> VerifyAsync(string address, string code, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var stored = await db.OneTimeCodes
            .Where(c => c.Email == address && c.ConsumedAt == null && c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (stored is null || stored.Attempts >= MaxAttempts) return false;

        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(stored.CodeHash), Encoding.ASCII.GetBytes(Hash(address, code)));
        if (ok) stored.ConsumedAt = now;
        else stored.Attempts++;
        await db.SaveChangesAsync(ct);
        return ok;
    }

    private static string Hash(string address, string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{address}:{code}")));
}
