using System.Text.RegularExpressions;

namespace Fatorgi.Api.Common;

public static partial class Rules
{
    /// <summary>The app keeps selling this long after the subscription's end; the server agrees.</summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromDays(3);

    /// <summary>A new shop's free trial.</summary>
    public static readonly TimeSpan TrialLength = TimeSpan.FromDays(3);

    public static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    public static bool IsEmail(string email) => email.Length <= 254 && EmailPattern().IsMatch(email);

    public static bool IsPassword(string? password) => password is { Length: >= 8 and <= 72 };

    /// <summary>SHA-256 of the machine, as the app computes it.</summary>
    public static bool IsFingerprint(string? value) => value is not null && FingerprintPattern().IsMatch(value);

    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex FingerprintPattern();
}
