using System.Security.Claims;
using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Common;

public static class AccountStatus
{
    public const string Active = "active";
    public const string Banned = "banned";
    public const string Expired = "expired";
    public const string Deleted = "deleted";
}

public sealed record Membership(
    Guid ShopId,
    string ShopName,
    string Role,
    string DisplayName,
    DateTimeOffset SubscriptionEndsAt);

/// <summary>
/// Who is calling, worked out from the database on every request (not from the token), so a
/// ban, a suspension or an expired subscription takes effect at once, even with a token that
/// has not expired yet. Mirrors the old <c>is_shop_member</c> and <c>my_account_status</c>.
/// </summary>
public sealed class Caller
{
    public Guid UserId { get; init; }
    public AppUser? User { get; init; }
    public string Status { get; init; } = AccountStatus.Deleted;

    /// <summary>The caller's shop; null when they have none or are not allowed in right now.</summary>
    public Membership? Membership { get; init; }

    public bool IsPlatformAdmin { get; init; }

    public bool IsActive => Status == AccountStatus.Active;
}

public sealed class CallerAccessor(
    IHttpContextAccessor http,
    FatorgiDb db,
    ShopScope scope,
    TimeProvider clock)
{
    private Caller? _caller;

    public static Guid? UserIdOf(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("sub"), out var id) ? id : null;

    public async Task<Caller?> GetAsync(CancellationToken ct)
    {
        if (_caller is not null) return _caller;
        var principal = http.HttpContext?.User;
        if (principal is null || UserIdOf(principal) is not { } userId) return null;
        _caller = await LoadAsync(userId, ct);
        if (_caller.Membership is { } m) scope.ShopId = m.ShopId;
        return _caller;
    }

    private async Task<Caller> LoadAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.DeletedAt is not null)
        {
            return new Caller { UserId = userId, User = user, Status = AccountStatus.Deleted };
        }

        var isAdmin = await db.PlatformAdmins.AnyAsync(a => a.UserId == userId, ct);
        var row = await (
            from m in db.ShopMembers.IgnoreQueryFilters([FatorgiDb.ShopFilter])
            join s in db.Shops on m.ShopId equals s.Id
            join o in db.Users on s.OwnerId equals o.Id
            where m.UserId == userId
            orderby m.CreatedAt
            select new { m, s, Owner = o }).FirstOrDefaultAsync(ct);

        var status = AccountStatus.Active;
        if (user.IsBanned(now))
        {
            status = AccountStatus.Banned;
        }
        else if (row is not null && row.Owner.Id != userId
                 && (row.Owner.DeletedAt is not null || row.Owner.IsBanned(now)))
        {
            status = AccountStatus.Banned;
        }
        else if (row is not null && row.s.SubscriptionEndsAt < now - Rules.GracePeriod)
        {
            status = AccountStatus.Expired;
        }

        Membership? membership = null;
        if (status == AccountStatus.Active && row is not null)
        {
            var name = !string.IsNullOrEmpty(row.m.DisplayName) ? row.m.DisplayName
                : !string.IsNullOrEmpty(user.DisplayName) ? user.DisplayName
                : (user.Email ?? "").Split('@')[0];
            membership = new Membership(
                row.s.Id, row.s.Name, ShopRoles.Normalize(row.m.Role), name, row.s.SubscriptionEndsAt);
        }

        return new Caller
        {
            UserId = userId,
            User = user,
            Status = status,
            Membership = membership,
            IsPlatformAdmin = isAdmin,
        };
    }
}
