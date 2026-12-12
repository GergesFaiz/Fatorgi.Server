using Microsoft.AspNetCore.Identity;

namespace Fatorgi.Api.Data;

/// <summary>An account. Ids are kept from Supabase Auth when accounts move over.</summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = "";

    /// <summary>Set on staff accounts: the shop that invited them. Staff cannot create shops.</summary>
    public Guid? StaffShopId { get; set; }

    /// <summary>The role a staff invite was made with (cashier or admin); applied on confirm.</summary>
    public string? StaffRole { get; set; }

    /// <summary>"allowlist" when the ban came from switching the owner's email off; lifting the switch lifts only those.</summary>
    public string? BannedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSignInAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public bool IsBanned(DateTimeOffset now) => LockoutEnd is { } end && end > now;
}

/// <summary>Rotating refresh token. Only the hash is stored.</summary>
public sealed class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string TokenHash { get; set; }

    /// <summary>Every token rotated from the same sign-in shares a family; reuse of an old one revokes the family.</summary>
    public Guid FamilyId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>A code emailed to prove the caller owns an address.</summary>
public sealed class OneTimeCode
{
    public Guid Id { get; set; }
    public required string Email { get; set; }
    public required string CodeHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

/// <summary>The provider's switch per email (owner and all their staff). No row means allowed.</summary>
public sealed class AllowedEmail
{
    public required string Email { get; set; }
    public string Note { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PlatformAdmin
{
    public Guid UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Shop
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public Guid OwnerId { get; set; }
    public DateTimeOffset SubscriptionEndsAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? BusinessType { get; set; }
    public DateTimeOffset? BusinessTypeAt { get; set; }

    /// <summary>JSON shared between the shop's devices; the server does not interpret it.</summary>
    public string? GramPrices { get; set; }

    public DateTimeOffset? GramPricesAt { get; set; }
    public int MaxDevices { get; set; } = 2;
    public DateTimeOffset TrialEndsAt { get; set; }
    public int? TrialDocumentCap { get; set; }
    public bool TrialEnabled { get; set; } = true;
}

public static class ShopRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Cashier = "cashier";

    /// <summary>"manager" is the old name of admin.</summary>
    public static string Normalize(string role) => role == "manager" ? Admin : role;

    public static bool CanManage(string role) => Normalize(role) is Owner or Admin;
}

public sealed class ShopMember : IShopScoped
{
    public Guid ShopId { get; set; }
    public Guid UserId { get; set; }
    public required string Role { get; set; }
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Device : IShopScoped
{
    public Guid Id { get; set; }
    public Guid ShopId { get; set; }
    public required string Code { get; set; }
    public string Name { get; set; } = "";
    public string? Fingerprint { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>The first shop each machine created: one free trial per device.</summary>
public sealed class TrialDevice
{
    public required string Fingerprint { get; set; }
    public Guid ShopId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SubscriptionEvent : IShopScoped
{
    public long Id { get; set; }
    public Guid ShopId { get; set; }
    public int Days { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Note { get; set; } = "";
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Plan
{
    public required string Code { get; set; }
    public required string NameAr { get; set; }
    public required string NameEn { get; set; }
    public int Days { get; set; }
    public long PricePiasters { get; set; }
    public int MaxDevices { get; set; }
    public int Sort { get; set; }
    public bool Active { get; set; } = true;
}

/// <summary>Single row (Id = 1): online payment on or off, and the manual-transfer contacts.</summary>
public sealed class PaymentOptions
{
    public int Id { get; set; } = 1;
    public bool OnlineEnabled { get; set; }
    public string WalletNumber { get; set; } = "";
    public string WhatsappNumber { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class PaymentStatus
{
    public const string Pending = "pending";
    public const string Paid = "paid";
    public const string Failed = "failed";
}

public sealed class Payment : IShopScoped
{
    public Guid Id { get; set; }
    public Guid ShopId { get; set; }
    public required string PlanCode { get; set; }
    public int Days { get; set; }
    public int MaxDevices { get; set; }
    public long AmountPiasters { get; set; }
    public string Status { get; set; } = PaymentStatus.Pending;
    public string? PaymobIntentionId { get; set; }
    public string? PaymobTxnId { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SettledAt { get; set; }
    public string? Raw { get; set; }
}

/// <summary>Rows that belong to one shop. Queries see only the current shop's rows unless they opt out.</summary>
public interface IShopScoped
{
    Guid ShopId { get; }
}
