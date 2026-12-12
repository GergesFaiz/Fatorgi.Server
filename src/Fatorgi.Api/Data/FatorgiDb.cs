using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Fatorgi.Api.Data;

/// <summary>The shop the current request works in. Set once the caller's membership is known.</summary>
public sealed class ShopScope
{
    public Guid? ShopId { get; set; }
}

public sealed class FatorgiDb(DbContextOptions<FatorgiDb> options, ShopScope scope)
    : IdentityUserContext<AppUser, Guid>(options)
{
    /// <summary>Name of the query filter that keeps each shop's rows apart.</summary>
    public const string ShopFilter = "Shop";

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<OneTimeCode> OneTimeCodes => Set<OneTimeCode>();
    public DbSet<AllowedEmail> AllowedEmails => Set<AllowedEmail>();
    public DbSet<PlatformAdmin> PlatformAdmins => Set<PlatformAdmin>();
    public DbSet<Shop> Shops => Set<Shop>();
    public DbSet<ShopMember> ShopMembers => Set<ShopMember>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<TrialDevice> TrialDevices => Set<TrialDevice>();
    public DbSet<SubscriptionEvent> SubscriptionEvents => Set<SubscriptionEvent>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<PaymentOptions> PaymentOptions => Set<PaymentOptions>();
    public DbSet<Payment> Payments => Set<Payment>();

    // Read by the query filters on every query, so each request sees its own shop.
    private Guid? CurrentShopId => scope.ShopId;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AppUser>(e =>
        {
            e.ToTable("users", "identity");
            e.Property(u => u.DisplayName).HasMaxLength(100);
            e.Property(u => u.StaffRole).HasMaxLength(20);
            e.Property(u => u.BannedBy).HasMaxLength(20);
        });
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserClaim<Guid>>().ToTable("user_claims", "identity");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<Guid>>().ToTable("user_logins", "identity");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>>().ToTable("user_tokens", "identity");

        builder.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens", "identity");
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.FamilyId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<OneTimeCode>(e =>
        {
            e.ToTable("one_time_codes", "identity");
            e.HasIndex(c => new { c.Email, c.CreatedAt });
        });
        builder.Entity<AllowedEmail>(e =>
        {
            e.ToTable("allowed_emails", "identity");
            e.HasKey(a => a.Email);
        });
        builder.Entity<PlatformAdmin>(e =>
        {
            e.ToTable("platform_admins", "identity");
            e.HasKey(a => a.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Shop>(e =>
        {
            e.ToTable("shops", t =>
            {
                t.HasCheckConstraint("ck_shops_name", "length(name) between 1 and 150");
                t.HasCheckConstraint("ck_shops_max_devices", "max_devices between 1 and 50");
                t.HasCheckConstraint("ck_shops_trial_document_cap", "trial_document_cap is null or trial_document_cap > 0");
            });
            e.Property(s => s.GramPrices).HasColumnType("jsonb");
            // One shop per account.
            e.HasIndex(s => s.OwnerId).IsUnique();
            e.HasOne<AppUser>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ShopMember>(e =>
        {
            e.ToTable("shop_members", t => t.HasCheckConstraint(
                "ck_shop_members_role", "role in ('owner', 'admin', 'cashier', 'manager')"));
            e.HasKey(m => new { m.ShopId, m.UserId });
            e.HasIndex(m => m.UserId);
            e.HasOne<Shop>().WithMany().HasForeignKey(m => m.ShopId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Device>(e =>
        {
            e.ToTable("devices");
            e.HasIndex(d => new { d.ShopId, d.Code }).IsUnique();
            e.HasIndex(d => new { d.ShopId, d.Fingerprint });
            e.HasOne<Shop>().WithMany().HasForeignKey(d => d.ShopId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TrialDevice>(e =>
        {
            e.ToTable("trial_devices");
            e.HasKey(t => t.Fingerprint);
            e.HasOne<Shop>().WithMany().HasForeignKey(t => t.ShopId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<SubscriptionEvent>(e =>
        {
            e.ToTable("subscription_events");
            e.HasOne<Shop>().WithMany().HasForeignKey(s => s.ShopId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Plan>(e =>
        {
            e.ToTable("plans");
            e.HasKey(p => p.Code);
        });
        builder.Entity<PaymentOptions>(e =>
        {
            e.ToTable("payment_options", t => t.HasCheckConstraint("ck_payment_options_single_row", "id = 1"));
            e.Property(p => p.Id).ValueGeneratedNever();
        });
        builder.Entity<Payment>(e =>
        {
            e.ToTable("payments", t => t.HasCheckConstraint(
                "ck_payments_status", "status in ('pending', 'paid', 'failed')"));
            e.Property(p => p.Raw).HasColumnType("jsonb");
            e.HasOne<Shop>().WithMany().HasForeignKey(p => p.ShopId).OnDelete(DeleteBehavior.Cascade);
        });

        foreach (var type in builder.Model.GetEntityTypes())
        {
            if (typeof(IShopScoped).IsAssignableFrom(type.ClrType))
            {
                builder.Entity(type.ClrType).HasQueryFilter(ShopFilter, ShopFilterFor(type.ClrType));
            }
        }
    }

    // e => CurrentShopId != null && e.ShopId == CurrentShopId
    private LambdaExpression ShopFilterFor(Type clrType)
    {
        var e = Expression.Parameter(clrType, "e");
        var current = Expression.Property(Expression.Constant(this), nameof(CurrentShopId));
        var shopId = Expression.Convert(Expression.Property(e, nameof(IShopScoped.ShopId)), typeof(Guid?));
        var body = Expression.AndAlso(
            Expression.NotEqual(current, Expression.Constant(null, typeof(Guid?))),
            Expression.Equal(shopId, current));
        return Expression.Lambda(body, e);
    }
}
