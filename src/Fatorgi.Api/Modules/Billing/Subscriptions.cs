using Fatorgi.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Modules.Billing;

/// <summary>The only clock is shops.subscription_ends_at. Every change is logged in subscription_events.</summary>
public sealed class Subscriptions(FatorgiDb db, TimeProvider clock)
{
    /// <summary>Extends from the later of the current end and now. Days may be negative (an admin correction).</summary>
    public async Task<DateTimeOffset?> ExtendAsync(Guid shopId, int days, string note, Guid? by, CancellationToken ct)
    {
        if (days == 0 || Math.Abs(days) > 3660) throw new ArgumentOutOfRangeException(nameof(days));
        var shop = await db.Shops.FirstOrDefaultAsync(s => s.Id == shopId, ct);
        if (shop is null) return null;
        var now = clock.GetUtcNow();
        shop.SubscriptionEndsAt = (shop.SubscriptionEndsAt > now ? shop.SubscriptionEndsAt : now).AddDays(days);
        db.SubscriptionEvents.Add(new SubscriptionEvent
        {
            ShopId = shopId,
            Days = days,
            EndsAt = shop.SubscriptionEndsAt,
            Note = note,
            CreatedBy = by,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return shop.SubscriptionEndsAt;
    }
}
