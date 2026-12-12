using Fatorgi.Api.Data;
using Microsoft.AspNetCore.Identity;

namespace Fatorgi.Api.Modules.Identity;

/// <summary>
/// Accepts the bcrypt hashes copied from Supabase Auth and asks Identity to re-hash them in its
/// own format on the next successful sign-in, so nobody has to reset their password.
/// </summary>
public sealed class SupabaseCompatiblePasswordHasher : IPasswordHasher<AppUser>
{
    private readonly PasswordHasher<AppUser> _identity = new();

    public string HashPassword(AppUser user, string password) => _identity.HashPassword(user, password);

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        if (hashedPassword.StartsWith("$2", StringComparison.Ordinal))
        {
            try
            {
                return BCrypt.Net.BCrypt.Verify(providedPassword, hashedPassword)
                    ? PasswordVerificationResult.SuccessRehashNeeded
                    : PasswordVerificationResult.Failed;
            }
            catch (BCrypt.Net.SaltParseException)
            {
                return PasswordVerificationResult.Failed;
            }
        }
        return _identity.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}
