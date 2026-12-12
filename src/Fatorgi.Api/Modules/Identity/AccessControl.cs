using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Identity;

/// <summary>Bans and the provider's per-email switch (which covers an owner and all their staff).</summary>
public sealed class AccessControl(FatorgiDb db, TokenService tokens, TimeProvider clock)
{
    public const string ByAllowlist = "allowlist";
    private static readonly TimeSpan Forever = TimeSpan.FromDays(36500);

    public async Task SetBannedAsync(AppUser user, bool banned, string? by, CancellationToken ct)
    {
        user.LockoutEnabled = true;
        user.LockoutEnd = banned ? clock.GetUtcNow() + Forever : null;
        user.BannedBy = banned ? by : null;
        await db.SaveChangesAsync(ct);
        if (banned) await tokens.RevokeAllAsync(user.Id, ct);
    }

    /// <summary>True when the email may hold an account (no row means allowed).</summary>
    public async Task<bool> EmailAllowedAsync(string email, CancellationToken ct) =>
        !await db.AllowedEmails.AnyAsync(a => a.Email == email && !a.Enabled, ct);

    public async Task RememberEmailAsync(string email, string note, CancellationToken ct)
    {
        if (await db.AllowedEmails.AnyAsync(a => a.Email == email, ct)) return;
        db.AllowedEmails.Add(new AllowedEmail { Email = email, Note = note, CreatedAt = clock.GetUtcNow() });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Switches an owner's email off (bans them and every staff account of their shop, and ends
    /// their sessions) or back on (lifts only the bans this switch set).
    /// </summary>
    public async Task SetEmailEnabledAsync(string email, bool enabled, string note, CancellationToken ct)
    {
        var row = await db.AllowedEmails.FirstOrDefaultAsync(a => a.Email == email, ct);
        if (row is null)
        {
            row = new AllowedEmail { Email = email, Note = note, CreatedAt = clock.GetUtcNow() };
            db.AllowedEmails.Add(row);
        }
        row.Enabled = enabled;
        await db.SaveChangesAsync(ct);

        var normalized = email.ToUpperInvariant();
        var ownedShops = from s in db.Shops
                         join o in db.Users on s.OwnerId equals o.Id
                         where o.NormalizedEmail == normalized
                         select (Guid?)s.Id;
        var admins = db.PlatformAdmins.Select(a => a.UserId);
        var affected = await db.Users
            .Where(u => u.NormalizedEmail == normalized || ownedShops.Contains(u.StaffShopId))
            .Where(u => !admins.Contains(u.Id))
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        foreach (var user in affected)
        {
            if (enabled && user.BannedBy == ByAllowlist)
            {
                await SetBannedAsync(user, false, null, ct);
            }
            else if (!enabled && !user.IsBanned(now))
            {
                await SetBannedAsync(user, true, ByAllowlist, ct);
            }
        }
    }
}
