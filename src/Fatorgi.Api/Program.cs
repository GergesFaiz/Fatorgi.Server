using System.Text.Json;
using System.Threading.RateLimiting;
using Fatorgi.Api.Common;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Admin;
using Fatorgi.Api.Modules.Billing;
using Fatorgi.Api.Modules.Identity;
using Fatorgi.Api.Modules.Licensing;
using Fatorgi.Api.Modules.Shops;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, config) => config
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());
if (!string.IsNullOrEmpty(builder.Configuration["Sentry:Dsn"]))
{
    builder.WebHost.UseSentry();
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    // The app's models already use snake_case (subscription_ends_at, device_id, ...).
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
});

builder.Services.AddScoped<ShopScope>();
builder.Services.AddDbContext<FatorgiDb>(o => o
    .UseNpgsql(builder.Configuration.GetConnectionString("Fatorgi"))
    .UseSnakeCaseNamingConvention());

builder.Services
    .AddIdentityCore<AppUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Lockout.AllowedForNewUsers = true;
        o.Password.RequiredLength = 8;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
    })
    .AddEntityFrameworkStores<FatorgiDb>();
builder.Services.AddScoped<IPasswordHasher<AppUser>, SupabaseCompatiblePasswordHasher>();

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.Section));
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection(SmtpOptions.Section));
builder.Services.Configure<LicenseOptions>(builder.Configuration.GetSection(LicenseOptions.Section));
builder.Services.Configure<PaymobOptions>(builder.Configuration.GetSection(PaymobOptions.Section));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((bearer, jwt) =>
    {
        bearer.MapInboundClaims = false;
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Value.Issuer,
            ValidAudience = jwt.Value.Audience,
            IssuerSigningKey = jwt.Value.Key(),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddScoped<CallerAccessor>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<CodeService>();
builder.Services.AddScoped<AccessControl>();
builder.Services.AddScoped<Subscriptions>();
builder.Services.AddSingleton<LicenseSigner>();
builder.Services.AddHttpClient<PaymobClient>(c => c.BaseAddress = new Uri("https://accept.paymob.com"));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.Section));
builder.Services.AddSingleton<RecentCodes>();
if (!string.IsNullOrEmpty(builder.Configuration["Smtp:Host"]))
{
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
}
else if (builder.Environment.IsDevelopment()
    || builder.Configuration.GetSection(EmailOptions.Section).Get<EmailOptions>() is { Logs: true })
{
    builder.Services.AddSingleton<IEmailSender, LogEmailSender>();
}
else
{
    // Without mail nobody could sign up; say so now instead of failing at every sign-up.
    throw new InvalidOperationException(
        "Set Smtp:Host, or Email:Mode=Log on a test server (codes then go to the log, not to email).");
}

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Sign-in, sign-up and codes: 10 a minute per client address by default.
    var perMinute = builder.Configuration.GetValue("RateLimit:AuthPerMinute", 10);
    o.AddPolicy(AuthEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<FatorgiDb>();

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<FatorgiDb>().Database.MigrateAsync();
}

app.UseSerilogRequestLogging();
app.UseExceptionHandler(e => e.Run(http =>
{
    http.Response.StatusCode = StatusCodes.Status500InternalServerError;
    return http.Response.WriteAsJsonAsync(new ErrorBody("unknown"));
}));
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapOpenApi();
app.MapHealthChecks("/health");
app.MapAuth();
app.MapShops();
app.MapStaff();
app.MapLicensing();
app.MapBilling();
app.MapAdmin();
app.MapTestCodes();

await app.RunAsync();

/// <summary>Entry point; public so the tests can host it.</summary>
public partial class Program;
