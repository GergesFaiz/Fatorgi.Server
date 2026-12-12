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

    /// <summary>Empty: codes are written to the log instead (development only).</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 587;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "Fatorgi <no-reply@fatorgi.app>";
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

public sealed partial class LogEmailSender(ILogger<LogEmailSender> log) : IEmailSender
{
    public Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        Logged(log, email, code);
        return Task.CompletedTask;
    }

    [LoggerMessage(LogLevel.Warning, "SMTP is not configured; code for {Email} is {Code}")]
    private static partial void Logged(ILogger logger, string email, string code);
}
