using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Api.Auth;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class AuthenticationTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    [Theory]
    [InlineData("acme", "wrong-secret", "payments:read", HttpStatusCode.Unauthorized)]
    [InlineData("unknown", Secret, "payments:read", HttpStatusCode.Unauthorized)]
    [InlineData("acme", Secret, "ledger:admin", HttpStatusCode.BadRequest)]
    [InlineData("acme", Secret, "payments:read", HttpStatusCode.OK)]
    public async Task Issues_tokens_only_for_valid_credentials_and_scopes(
        string clientId, string secret, string scope, HttpStatusCode expected)
    {
        using var client = CreateAnonymousClient();

        using var response = await RequestTokenAsync(client, clientId, secret, scope);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-token")]
    public async Task Rejects_requests_without_a_valid_token(string? token)
    {
        using var client = CreateAnonymousClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        using var response = await client.GetAsync("/v1/payments", CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Requires_the_scope_of_each_operation()
    {
        using var reader = await CreateClientAsync(scope: "payments:read");
        using var writer = await CreateClientAsync(scope: "payments:write");

        using var write = await PostPaymentAsync(reader, "key", PaymentRequest());
        using var list = await writer.GetAsync("/v1/payments", CancellationToken);
        using var get = await writer.GetAsync($"/v1/payments/{Guid.CreateVersion7()}", CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
    }

    [Theory]
    [InlineData("Auth:SigningKeyPem", "Auth:Issuer", "https://payments.example.com/")]
    [InlineData("Auth:Issuer", "Auth:SigningKeyPem", "unused")]
    public async Task Outside_development_the_signing_key_and_issuer_are_required(
        string missing, string presentKey, string presentValue)
    {
        await using var factory = CreateFactory(
            ("environment", "Production"), (missing, ""), (presentKey, presentValue));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(missing, exception.ToString());
    }

    [Fact]
    public async Task A_configured_issuer_makes_tokens_valid_on_every_host_name()
    {
        await using var factory = CreateFactory(("Auth:Issuer", "https://payments.example.com/"));
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri("http://public.example.com");
        using var response = await RequestTokenAsync(client, "acme", Secret, "payments:read");
        var token = (await ReadJsonAsync(response)).GetProperty("access_token").GetString();

        var request = new HttpRequestMessage(HttpMethod.Get, "http://internal.example.com/v1/payments");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var list = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
    }

    [Fact]
    public async Task Tokens_are_only_accepted_in_the_authorization_header()
    {
        using var authorized = await CreateClientAsync();
        using var anonymous = CreateAnonymousClient();
        var token = authorized.DefaultRequestHeaders.Authorization!.Parameter!;

        using var query = await anonymous.GetAsync($"/v1/payments?access_token={token}", CancellationToken);
        using var form = await anonymous.PostAsync("/v1/payments", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["access_token"] = token }), CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, form.StatusCode);
    }

    [Fact]
    public async Task Null_characters_in_credentials_are_a_bad_request()
    {
        using var client = CreateAnonymousClient();
        using var form = new StringContent(
            "grant_type=client_credentials&client_id=%00&client_secret=x", Encoding.UTF8,
            "application/x-www-form-urlencoded");
        using var basic = new HttpRequestMessage(HttpMethod.Post, "/connect/token")
        {
            Content = new FormUrlEncodedContent(
                new Dictionary<string, string> { ["grant_type"] = "client_credentials" })
        };
        basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("%00:x"u8));

        using var formResponse = await client.PostAsync("/connect/token", form, CancellationToken);
        using var basicResponse = await client.SendAsync(basic, CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, formResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, basicResponse.StatusCode);
    }

    [Theory]
    [InlineData("https://localhost", HttpStatusCode.OK)]
    [InlineData("http://localhost", HttpStatusCode.BadRequest)]
    public async Task Outside_development_tokens_are_only_issued_over_https(string address, HttpStatusCode expected)
    {
        using var rsa = RSA.Create(2048);
        await using var factory = CreateFactory(
            ("environment", "Production"),
            ("Auth:SigningKeyPem", rsa.ExportPkcs8PrivateKeyPem()),
            ("Auth:Issuer", "https://payments.example.com/"));
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri(address);

        using var response = await RequestTokenAsync(client, "acme", Secret, "payments:read");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Seeding_twice_does_not_duplicate_merchants()
    {
        await Services.SeedMerchantsAsync();

        await using var context = CreateContext();
        Assert.Equal(2, await context.Merchants.CountAsync(CancellationToken));
    }
}
