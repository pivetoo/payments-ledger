using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Webhooks;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class MerchantWebhookTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    private const string Url = "https://merchant.example.com/hooks";

    [Fact]
    public async Task Registering_returns_the_secret_once_and_stores_it_encrypted()
    {
        using var client = await CreateClientAsync();

        using var response = await RegisterAsync(client, Url);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var json = await ReadJsonAsync(response);
        var secret = json.GetProperty("secret").GetString()!;
        Assert.StartsWith("whsec_", secret);
        Assert.Equal(Url, json.GetProperty("url").GetString());
        await using var context = CreateContext();
        var endpoint = await context.WebhookEndpoints.SingleAsync(CancellationToken);
        Assert.Equal(json.GetProperty("id").GetGuid(), endpoint.Id);
        Assert.True(endpoint.Active);
        Assert.DoesNotContain(secret, Encoding.Latin1.GetString(endpoint.SecretEncrypted));
        Assert.Equal(
            secret, new SecretProtector(ApiFactory.WebhookEncryptionKey).Decrypt(endpoint.SecretEncrypted, endpoint.Id));
    }

    [Fact]
    public async Task Each_endpoint_has_its_own_secret()
    {
        using var client = await CreateClientAsync();

        using var first = await RegisterAsync(client, Url);
        using var second = await RegisterAsync(client, Url);

        Assert.NotEqual(
            (await ReadJsonAsync(first)).GetProperty("secret").GetString(),
            (await ReadJsonAsync(second)).GetProperty("secret").GetString());
    }

    [Theory]
    [InlineData("""{"url": "not a url"}""")]
    [InlineData("""{"url": null}""")]
    [InlineData("{}")]
    public async Task Rejects_an_invalid_url(string body)
    {
        using var client = await CreateClientAsync();

        using var response = await client.PostAsync(
            "/v1/webhook-endpoints", new StringContent(body, Encoding.UTF8, "application/json"), CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadJsonAsync(response)).GetProperty("errors").TryGetProperty("url", out _));
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.Created)]
    [InlineData("Production", HttpStatusCode.BadRequest)]
    public async Task Plain_http_is_only_accepted_in_development(string environment, HttpStatusCode expected)
    {
        await using var factory = CreateFactory(
            ("environment", environment), ("Auth:Issuer", "https://payments.example.com/"));
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        using var tokenResponse = await RequestTokenAsync(client, "acme", Secret, AllScopes);
        client.DefaultRequestHeaders.Authorization = new(
            "Bearer", (await ReadJsonAsync(tokenResponse)).GetProperty("access_token").GetString());

        using var response = await RegisterAsync(client, "http://merchant.example.com/hooks");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Lists_deliveries_newest_first_without_secrets()
    {
        using var client = await CreateClientAsync();
        var endpointId = await CreateEndpointAsync(client);
        var first = await AddDeliveryAsync(endpointId);
        var second = await AddDeliveryAsync(endpointId, 500);

        var page = await GetAsync(client, "?limit=1");
        var next = await GetAsync(client, $"?limit=1&cursor={page.GetProperty("next_cursor").GetGuid()}");

        var delivery = Assert.Single(page.GetProperty("data").EnumerateArray());
        Assert.Equal(second.Id, delivery.GetProperty("id").GetGuid());
        Assert.Equal(endpointId, delivery.GetProperty("endpoint_id").GetGuid());
        Assert.Equal(second.EventId, delivery.GetProperty("event_id").GetGuid());
        Assert.Equal("payment.succeeded", delivery.GetProperty("event_type").GetString());
        Assert.Equal("pending", delivery.GetProperty("status").GetString());
        Assert.Equal(1, delivery.GetProperty("attempts").GetInt32());
        Assert.Equal(500, delivery.GetProperty("last_response_code").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, delivery.GetProperty("next_attempt_at").ValueKind);
        Assert.Equal(first.Id, next.GetProperty("data")[0].GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("next_cursor").ValueKind);
        Assert.DoesNotContain("whsec_", page.GetRawText());
    }

    [Fact]
    public async Task Filters_deliveries_by_status()
    {
        using var client = await CreateClientAsync();
        var endpointId = await CreateEndpointAsync(client);
        await AddDeliveryAsync(endpointId);
        var delivered = await AddDeliveryAsync(endpointId, 204);

        var page = await GetAsync(client, "?status=delivered");
        using var invalid = await client.GetAsync("/v1/webhook-deliveries?status=other&limit=0", CancellationToken);

        Assert.Equal(
            delivered.Id, Assert.Single(page.GetProperty("data").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await ReadJsonAsync(invalid)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("status", out _) && errors.TryGetProperty("limit", out _));
    }

    [Fact]
    public async Task A_merchant_neither_sees_nor_retries_deliveries_of_another()
    {
        using var acme = await CreateClientAsync();
        using var globex = await CreateClientAsync("globex");
        var delivery = await AddDeliveryAsync(await CreateEndpointAsync(acme), 200);

        var page = await GetAsync(globex, "");
        using var retry = await RetryAsync(globex, delivery.Id);

        Assert.Empty(page.GetProperty("data").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
        Assert.Equal(DeliveryStatus.Delivered, (await FindAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_finished_delivery_can_be_sent_again()
    {
        using var client = await CreateClientAsync();
        var delivery = await AddDeliveryAsync(await CreateEndpointAsync(client), 200);

        using var response = await RetryAsync(client, delivery.Id);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("pending", (await ReadJsonAsync(response)).GetProperty("status").GetString());
        var stored = await FindAsync(delivery.Id);
        Assert.Equal(DeliveryStatus.Pending, stored.Status);
        Assert.True(stored.NextAttemptAt <= DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task A_pending_delivery_cannot_be_sent_again()
    {
        using var client = await CreateClientAsync();
        var delivery = await AddDeliveryAsync(await CreateEndpointAsync(client), 500);

        using var response = await RetryAsync(client, delivery.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, (await FindAsync(delivery.Id)).Attempts);
    }

    [Fact]
    public async Task Of_many_simultaneous_retries_only_one_is_accepted()
    {
        using var client = await CreateClientAsync();
        var delivery = await AddDeliveryAsync(await CreateEndpointAsync(client), 200);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var response = await RetryAsync(client, delivery.Id);
            return response.StatusCode;
        }));

        Assert.Single(statuses, HttpStatusCode.Accepted);
        Assert.Equal(9, statuses.Count(status => status == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_delivery_of_an_inactive_endpoint_cannot_be_sent_again()
    {
        using var client = await CreateClientAsync();
        var delivery = await AddDeliveryAsync(await CreateEndpointAsync(client), 200);
        await using (var context = CreateContext())
        {
            await context.WebhookEndpoints.ExecuteUpdateAsync(
                set => set.SetProperty(endpoint => endpoint.Active, false), CancellationToken);
        }

        using var response = await RetryAsync(client, delivery.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Requires_the_right_scope()
    {
        using var anonymous = CreateAnonymousClient();
        using var reader = await CreateClientAsync(scope: "payments:read");
        using var writer = await CreateClientAsync(scope: "payments:write");

        using var withoutToken = await RegisterAsync(anonymous, Url);
        using var register = await RegisterAsync(reader, Url);
        using var retry = await RetryAsync(reader, Guid.NewGuid());
        using var list = await writer.GetAsync("/v1/webhook-deliveries", CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, register.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
    }

    [Fact]
    public async Task The_api_does_not_start_without_the_encryption_key()
    {
        await using var factory = CreateFactory(("Webhooks:EncryptionKey", ""));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Webhooks:EncryptionKey", exception.ToString());
    }

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string url) =>
        client.PostAsJsonAsync("/v1/webhook-endpoints", new { url }, CancellationToken);

    private static async Task<Guid> CreateEndpointAsync(HttpClient client)
    {
        using var response = await RegisterAsync(client, Url);
        return (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string query) =>
        await client.GetFromJsonAsync<JsonElement>($"/v1/webhook-deliveries{query}", CancellationToken);

    private static Task<HttpResponseMessage> RetryAsync(HttpClient client, Guid id) =>
        client.PostAsync($"/v1/webhook-deliveries/{id}/retry", null, CancellationToken);

    private async Task<WebhookDelivery> AddDeliveryAsync(Guid endpointId, int? responseCode = null)
    {
        // Ids are ordered by time, with a precision of one millisecond.
        await Task.Delay(5, CancellationToken);
        var now = DateTimeOffset.UtcNow;
        var delivery = WebhookDelivery.Create(endpointId, Guid.CreateVersion7(), "payment.succeeded", "{}", now);
        if (responseCode is { } code)
        {
            delivery.RecordAttempt(code, now, jitter: 0);
        }

        await using var context = CreateContext();
        context.WebhookDeliveries.Add(delivery);
        await context.SaveChangesAsync(CancellationToken);
        return delivery;
    }

    private async Task<WebhookDelivery> FindAsync(Guid id)
    {
        await using var context = CreateContext();
        return await context.WebhookDeliveries.AsNoTracking().SingleAsync(row => row.Id == id, CancellationToken);
    }
}
