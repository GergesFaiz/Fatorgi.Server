using System.Collections.Concurrent;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Fatorgi.Api.Modules.Identity;

public interface IEmailSender
{
    Task SendCodeAsync(string email, string code, CancellationToken ct);
}

public sealed class SmtpOptions
{
    public const string Section = "Smtp";

    /// <summary>Empty: no mail is sent; see <see cref="EmailOptions"/>.</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 587;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "Fatorgi <no-reply@fatorgi.app>";
}

/// <summary>
/// What happens to codes when no SMTP server is set. Development always logs them. Elsewhere the
/// server refuses to start, unless Mode is "Log": a test server with no mail (MonsterASP free).
/// </summary>
public sealed class EmailOptions
{
    public const string Section = "Email";
    public const string LogMode = "Log";

    public string Mode { get; set; } = "";

    /// <summary>
    /// With Mode "Log": a secret of 16+ characters that turns on POST /api/v1/test/last-code, so a
    /// tester can read the code without the server's log. Empty: the endpoint does not exist.
    /// </summary>
    public string TestKey { get; set; } = "";

    public bool Logs => string.Equals(Mode, LogMode, StringComparison.OrdinalIgnoreCase);
    public bool TestEndpoint => Logs && TestKey.Length >= 16;
}

public sealed class SmtpEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    public async Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        var o = options.Value;
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(o.From));
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = $"كود فاتورجي: {code}";
        message.Body = new TextPart("plain")
        {
            Text = $"كود التأكيد بتاعك: {code}\nصالح لمدة 10 دقايق. لو مش انت اللي طلبته، تجاهل الرسالة.\n\n"
                + $"Your Fatorgi code: {code}\nIt expires in 10 minutes.",
        };

        using var client = new SmtpClient();
        await client.ConnectAsync(o.Host, o.Port, SecureSocketOptions.StartTlsWhenAvailable, ct);
        if (o.User.Length > 0) await client.AuthenticateAsync(o.User, o.Password, ct);
        await client.SendAsync(message, cancellationToken: ct);
        await client.DisconnectAsync(true, ct);
    }
}

/// <summary>The last code sent to each address, kept in memory for the test endpoint.</summary>
public sealed class RecentCodes
{
    private const int Max = 1000;
    private readonly ConcurrentDictionary<string, string> _codes = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string email, string code)
    {
        if (_codes.Count >= Max) _codes.Clear();
        _codes[email.Trim()] = code;
    }

    public string? Of(string email) => _codes.TryGetValue(email.Trim(), out var code) ? code : null;
}

public sealed partial class LogEmailSender(ILogger<LogEmailSender> log, RecentCodes recent) : IEmailSender
{
    public Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        recent.Add(email, code);
        Logged(log, email, code);
        return Task.CompletedTask;
    }

    [LoggerMessage(LogLevel.Warning, "No SMTP (test mode): code for {Email} is {Code}")]
    private static partial void Logged(ILogger logger, string email, string code);
}

public static class TestCodeEndpoints
{
    public sealed record LastCodeRequest(string? Email);

    /// <summary>Test servers only (Email:Mode=Log with Email:TestKey): the last code sent to an address.</summary>
    public static void MapTestCodes(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<IOptions<EmailOptions>>().Value;
        if (!options.TestEndpoint) return;
        var expected = System.Text.Encoding.UTF8.GetBytes(options.TestKey);
        app.MapPost("/api/v1/test/last-code", (LastCodeRequest body, HttpRequest request, RecentCodes recent) =>
        {
            var given = System.Text.Encoding.UTF8.GetBytes(request.Headers["X-Test-Key"].ToString());
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(given, expected))
            {
                return Results.Unauthorized();
            }
            return recent.Of(body.Email ?? "") is { } code ? Results.Ok(new { code }) : Results.NotFound();
        }).RequireRateLimiting(AuthEndpoints.RateLimitPolicy).ExcludeFromDescription();
    }
}
