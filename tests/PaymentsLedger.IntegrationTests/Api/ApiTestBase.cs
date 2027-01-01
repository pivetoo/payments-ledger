using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Api;

[Collection(PostgresCollection.Name)]
[Trait("Requires", "Docker")]
public abstract class ApiTestBase(PostgresFixture postgres) : IAsyncLifetime
{
    protected const string Secret = "test-secret";
    protected const string AllScopes = "payments:read payments:write";
    protected const string AdminScope = "ledger:admin";

    private string _connectionString = null!;
    private ApiFactory _factory = null!;

    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    protected IServiceProvider Services => _factory.Services;

    public async ValueTask InitializeAsync()
    {
        _connectionString = await postgres.CreateDatabaseAsync();

        _factory = CreateFactory();
        await _factory.Services.SeedClientsAsync();
    }

    protected ApiFactory CreateFactory(params (string Key, string Value)[] extraSettings)
    {
        // Smaller than the number of concurrent requests in the tests, as it would be in production.
        var pooled = new NpgsqlConnectionStringBuilder(_connectionString) { Pooling = true, MaxPoolSize = 20 };

        var settings = new Dictionary<string, string>
        {
            ["Seed:Merchants:0:Name"] = "Acme",
            ["Seed:Merchants:0:ClientId"] = "acme",
            ["Seed:Merchants:0:ClientSecret"] = Secret,
            ["Seed:Merchants:0:FeeBps"] = "400",
            ["Seed:Merchants:1:Name"] = "Globex",
            ["Seed:Merchants:1:ClientId"] = "globex",
            ["Seed:Merchants:1:ClientSecret"] = Secret,
            ["Seed:Merchants:1:FeeBps"] = "250",
            ["Seed:Admins:0:Name"] = "Finance",
            ["Seed:Admins:0:ClientId"] = "finance",
            ["Seed:Admins:0:ClientSecret"] = Secret
        };
        foreach (var (key, value) in extraSettings)
        {
            settings[key] = value;
        }

        return new ApiFactory(pooled.ConnectionString, "amqp://test:test@127.0.0.1:1", settings);
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    protected PaymentsDbContext CreateContext() => PostgresFixture.CreateContext(_connectionString);

    protected HttpClient CreateAnonymousClient() => _factory.CreateClient();

    protected async Task<HttpClient> CreateClientAsync(
        string clientId = "acme", string scope = AllScopes, ApiFactory? factory = null)
    {
        var client = (factory ?? _factory).CreateClient();
        using var response = await RequestTokenAsync(client, clientId, Secret, scope);
        response.EnsureSuccessStatusCode();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await ReadJsonAsync(response)).GetProperty("access_token").GetString());
        return client;
    }

    protected static Task<HttpResponseMessage> RequestTokenAsync(
        HttpClient client, string clientId, string secret, string scope) =>
        client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
            ["scope"] = scope
        }), CancellationToken);

    protected static object PaymentRequest(long amount = 10_000, string reference = "order-1") =>
        new { amount, currency = "BRL", payment_token = "tok_success", reference };

    protected static Task<HttpResponseMessage> PostPaymentAsync(HttpClient client, string? key, object body) =>
        PostPaymentAsync(client, key, JsonContent.Create(body));

    protected static Task<HttpResponseMessage> PostPaymentAsync(HttpClient client, string? key, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/payments") { Content = content };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return client.SendAsync(request, CancellationToken);
    }

    protected static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
}
