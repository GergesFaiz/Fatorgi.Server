using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;

namespace Fatorgi.Api.Tests;

/// <summary>A production server with no SMTP, run as a test server (Email:Mode=Log), like MonsterASP free.</summary>
public sealed class NoMailTestHost : TestHost
{
    public const string Key = "a-test-key-of-enough-length";

    protected override bool UsesFakeEmail => false;

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Email:Mode", "Log");
        builder.UseSetting("Email:TestKey", Key);
    }
}

public sealed class TestServerTests(NoMailTestHost host) : IClassFixture<NoMailTestHost>
{
    [Fact]
    public async Task With_no_mail_a_tester_reads_the_code_with_the_key_and_signs_up()
    {
        var client = host.CreateClient();
        const string email = "tester@example.com";
        (await client.PostAsJsonAsync("/api/v1/auth/sign-up", new { email, name = "T" })).EnsureSuccessStatusCode();

        var noKey = await client.PostAsJsonAsync("/api/v1/test/last-code", new { email });
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/test/last-code")
        {
            Content = JsonContent.Create(new { email = "Tester@Example.com" }),
        };
        request.Headers.Add("X-Test-Key", NoMailTestHost.Key);
        var code = (await TestHost.ReadAsync(await client.SendAsync(request))).GetProperty("code").GetString();

        await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/verify", new { email, code }));
    }

    [Fact]
    public async Task With_no_paymob_keys_paying_online_says_billing_is_not_configured()
    {
        var client = host.CreateClient();
        var email = $"payer-{Guid.NewGuid():N}@example.com";
        (await client.PostAsJsonAsync("/api/v1/auth/sign-up", new { email, name = "P" })).EnsureSuccessStatusCode();
        using var read = new HttpRequestMessage(HttpMethod.Post, "/api/v1/test/last-code") { Content = JsonContent.Create(new { email }) };
        read.Headers.Add("X-Test-Key", NoMailTestHost.Key);
        var code = (await TestHost.ReadAsync(await client.SendAsync(read))).GetProperty("code").GetString();
        client.Authorize(await TestHost.ReadAsync(await client.PostAsJsonAsync("/api/v1/auth/verify", new { email, code })));

        var response = await client.PostAsJsonAsync("/api/v1/billing/payments", new { plan_code = "monthly" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("billing_not_configured", await TestHost.ErrorAsync(response));
    }

    [Fact]
    public void A_production_server_with_no_mail_and_no_test_mode_refuses_to_start()
    {
        using var plain = new NoTestModeHost();
        var error = Assert.ThrowsAny<Exception>(() => plain.CreateClient());
        Assert.Contains("Email:Mode=Log", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class NoTestModeHost : TestHost
    {
        protected override bool UsesFakeEmail => false;

        protected override void Configure(IWebHostBuilder builder) => builder.UseEnvironment("Production");
    }
}

public sealed class TestEndpointTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task The_code_endpoint_does_not_exist_without_test_mode()
    {
        var response = await host.CreateClient().PostAsJsonAsync("/api/v1/test/last-code", new { email = "x@example.com" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
