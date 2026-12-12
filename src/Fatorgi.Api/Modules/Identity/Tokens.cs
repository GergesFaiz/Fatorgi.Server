using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Fatorgi.Api.Modules.Identity;

public sealed class JwtOptions
{
    public const string Section = "Jwt";

    public string Issuer { get; set; } = "fatorgi";
    public string Audience { get; set; } = "fatorgi-app";

    /// <summary>Base64, at least 32 bytes. From the secret store, never from the repo.</summary>
    public string SigningKey { get; set; } = "";

    public int AccessMinutes { get; set; } = 15;
    public int RefreshDays { get; set; } = 30;

    public SymmetricSecurityKey Key()
    {
        var bytes = Convert.FromBase64String(SigningKey);
        if (bytes.Length < 32) throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes.");
        return new SymmetricSecurityKey(bytes);
    }
}

public sealed record TokenPair(string AccessToken, string RefreshToken, int ExpiresIn, Guid UserId);

/// <summary>What a refresh gave: new tokens, or neither them nor a ban when only the session is over.</summary>
public readonly record struct RefreshResult(TokenPair? Pair, bool Banned = false);

/// <summary>Short access tokens and rotating refresh tokens. Reusing a rotated refresh token revokes its whole family.</summary>
public sealed class TokenService(FatorgiDb db, IOptions<JwtOptions> options, TimeProvider clock)
{
    private readonly JwtOptions _options = options.Value;

    public async Task<TokenPair> IssueAsync(AppUser user, CancellationToken ct)
    {
        var pair = await NewPairAsync(user.Id, Guid.NewGuid(), ct);
        user.LastSignInAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return pair;
    }

    /// <summary>No pair when the token is unknown, expired or revoked. A ban revokes the tokens too, so it is checked
    /// first: the app must tell "disabled" from "sign in again".</summary>
    public async Task<RefreshResult> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = Hash(refreshToken);
        var stored = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (stored is null) return default;

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == stored.UserId, ct);
        var banned = user is null || user.DeletedAt is not null || user.IsBanned(now);
        if (stored.RevokedAt is not null)
        {
            // An old token came back: someone else may hold the family. End it.
            await RevokeFamilyAsync(stored.FamilyId, ct);
            return new RefreshResult(null, banned);
        }
        if (banned) return new RefreshResult(null, Banned: true);
        if (stored.ExpiresAt <= now) return default;

        stored.RevokedAt = now;
        var pair = await NewPairAsync(stored.UserId, stored.FamilyId, ct);
        await db.SaveChangesAsync(ct);
        return new RefreshResult(pair);
    }

    public async Task SignOutAsync(string refreshToken, CancellationToken ct)
    {
        var hash = Hash(refreshToken);
        var stored = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (stored is not null) await RevokeFamilyAsync(stored.FamilyId, ct);
    }

    /// <summary>Ends every session of the user (ban, removal, password change).</summary>
    public Task<int> RevokeAllAsync(Guid userId, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, clock.GetUtcNow()), ct);

    private Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, clock.GetUtcNow()), ct);

    private Task<TokenPair> NewPairAsync(Guid userId, Guid familyId, CancellationToken ct)
    {
        _ = ct;
        var now = clock.GetUtcNow();
        var refresh = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = Hash(refresh),
            FamilyId = familyId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(_options.RefreshDays),
        });

        var access = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            Subject = new ClaimsIdentity([
                new Claim("sub", userId.ToString()),
                new Claim("jti", Guid.NewGuid().ToString()),
            ]),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddMinutes(_options.AccessMinutes).UtcDateTime,
            SigningCredentials = new SigningCredentials(_options.Key(), SecurityAlgorithms.HmacSha256),
        });
        return Task.FromResult(new TokenPair(access, refresh, _options.AccessMinutes * 60, userId));
    }

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
