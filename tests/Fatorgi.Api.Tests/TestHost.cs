using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Fatorgi.Api.Data;
using Fatorgi.Api.Modules.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;

namespace Fatorgi.Api.Tests;

/// <summary>Captures the codes the server emails.</summary>
public sealed class FakeEmail : IEmailSender
{
    public ConcurrentDictionary<string, string> Codes { get; } = new();

    public Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        Codes[email] = code;
        return Task.CompletedTask;
    }
}

/// <summary>
/// The real app on a fresh Postgres database per test class. Set FATORGI_TEST_DB to a server
/// connection string (default: local postgres/pg).
/// </summary>
public class TestHost : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string HmacSecret = "test-hmac-secret";

    private static readonly string DbServer = Environment.GetEnvironmentVariable("FATORGI_TEST_DB")
        ?? "Host=localhost;Username=postgres;Password=pg";

    private readonly string _database = $"fatorgi_test_{Guid.NewGuid():N}";

    public FakeEmail Email { get; } = new();
    public Ed25519PublicKeyParameters LicensePublicKey { get; }
    private readonly string _licensePrivateKey;

    public TestHost()
    {
        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();
        LicensePublicKey = (Ed25519PublicKeyParameters)pair.Public;
        _licensePrivateKey = Convert.ToBase64String(PrivateKeyInfoFactory.CreatePrivateKeyInfo(pair.Private).GetEncoded());
    }

    public string ConnectionString => $"{DbServer};Database={_database}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Fatorgi", ConnectionString);
        builder.UseSetting("Jwt:SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        builder.UseSetting("License:PrivateKey", _licensePrivateKey);
        builder.UseSetting("Paymob:HmacSecret", HmacSecret);
        // Tests sign in many times from one address.
        builder.UseSetting("RateLimit:AuthPerMinute", "100000");
        if (UsesFakeEmail)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(Email);
            });
        }
        Configure(builder);
    }

    /// <summary>False: the server picks its own email sender, as in production.</summary>
    protected virtual bool UsesFakeEmail => true;

    /// <summary>More settings for a host that runs differently.</summary>
    protected virtual void Configure(IWebHostBuilder builder)
    {
    }

    public async Task InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(DbServer))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"create database {_database}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        await WithDbAsync(db => db.Database.MigrateAsync());
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(DbServer);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"drop database if exists {_database} with (force)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task WithDbAsync(Func<FatorgiDb, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<FatorgiDb>());
    }

    public async Task<T> WithDbAsync<T>(Func<FatorgiDb, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<FatorgiDb>());
    }

    /// <summary>A client signed in as a brand-new owner with a shop. Returns the client and shop id.</summary>
    public async Task<(HttpClient Client, Guid ShopId, string Email)> NewOwnerAsync(string? fingerprint = null)
    {
        var email = $"owner-{Guid.NewGuid():N}@example.com";
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/v1/auth/sign-up", new { email, name = "Owner" })).EnsureSuccessStatusCode();
        var tokens = await ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/verify", new { email, code = Email.Codes[email] }));
        client.Authorize(tokens);
        (await client.PostAsJsonAsync("/api/v1/auth/password", new { password = "owner-password" })).EnsureSuccessStatusCode();
        var shop = await ReadAsync(await client.PostAsJsonAsync("/api/v1/shops", new { name = "My shop", fingerprint }));
        return (client, shop.GetProperty("id").GetGuid(), email);
    }

    /// <summary>Invites and confirms a staff account, then returns a client signed in as them.</summary>
    public async Task<(HttpClient Client, Guid UserId)> NewStaffAsync(HttpClient manager, string role)
    {
        var email = $"{role}-{Guid.NewGuid():N}@example.com";
        (await manager.PostAsJsonAsync("/api/v1/staff", new { email, name = role, role })).EnsureSuccessStatusCode();
        var confirmed = await ReadAsync(await manager.PostAsJsonAsync("/api/v1/staff/confirm",
            new { email, code = Email.Codes[email], password = "staff-password" }));
        var client = CreateClient();
        client.Authorize(await ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/sign-in",
            new { email, password = "staff-password" })));
        return (client, confirmed.GetProperty("user_id").GetGuid());
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static async Task<string> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;
}

public static class ClientExtensions
{
    public static void Authorize(this HttpClient client, JsonElement tokens) =>
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());
}
