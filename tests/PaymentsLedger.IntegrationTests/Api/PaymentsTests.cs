using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class PaymentsTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    [Fact]
    public async Task Stores_the_event_together_with_the_payment()
    {
        using var client = await CreateClientAsync();

        using var response = await PostPaymentAsync(client, "key-1", PaymentRequest());

        var id = (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
        await using var context = CreateContext();
        var message = await context.OutboxMessages.SingleAsync(CancellationToken);
        Assert.Equal("payment.created", message.Type);
        Assert.Equal($$"""{"payment_id":"{{id}}"}""", message.Payload);
        Assert.Null(message.PublishedAt);
    }

    [Fact]
    public async Task Stores_nothing_when_the_event_cannot_be_stored()
    {
        using var client = await CreateClientAsync();
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "ALTER TABLE outbox_messages ADD CONSTRAINT ck_reject CHECK (false)", CancellationToken);

        using var response = await PostPaymentAsync(client, "key-1", PaymentRequest());

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0, await context.Payments.CountAsync(CancellationToken));
        Assert.Equal(0, await context.IdempotencyRecords.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Creates_a_pending_payment()
    {
        using var client = await CreateClientAsync();

        using var response = await PostPaymentAsync(client, "order-1042", PaymentRequest(reference: "order-1042"));
        var body = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal($"/v1/payments/{body.GetProperty("id").GetGuid()}", response.Headers.Location?.ToString());
        Assert.Equal("pending", body.GetProperty("status").GetString());
        Assert.Equal(10_000, body.GetProperty("amount").GetInt64());
        Assert.Equal(0, body.GetProperty("refunded_amount").GetInt64());
        Assert.Equal("BRL", body.GetProperty("currency").GetString());
        Assert.Equal("order-1042", body.GetProperty("reference").GetString());
        Assert.False(body.TryGetProperty("payment_token", out _));

        using var get = await client.GetAsync(response.Headers.Location, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(body.GetRawText(), (await ReadJsonAsync(get)).GetRawText());
    }

    public static TheoryData<string> InvalidBodies =>
    [
        "",
        "null",
        "[]",
        "{",
        "{}",
        Body(amount: "0"),
        Body(amount: "-1"),
        Body(amount: "10.5"),
        Body(amount: "\"100\""),
        Body(amount: "100000000000"),
        Body(amount: "99999999999999999999"),
        Body(currency: "EUR"),
        Body(currency: "brl"),
        Body(currency: "1"),
        Body(token: "4242424242424242"),
        Body(reference: ""),
        Body(reference: "   "),
        Body(reference: "a\\u0000b"),
        Body(reference: "\\ud800"),
        Body(reference: new string('x', 256)),
        Body().Replace("}", ", \"unknown\": 1}"),
        Body().Replace("}", ", \"amount\": 1}")
    ];

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task Rejects_invalid_bodies_without_storing_anything(string json)
    {
        using var client = await CreateClientAsync();

        using var response = await PostPaymentAsync(
            client, "key", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        await using var context = CreateContext();
        Assert.Equal(0, await context.Payments.CountAsync(CancellationToken));
        Assert.Equal(0, await context.IdempotencyRecords.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Validation_errors_name_every_invalid_field()
    {
        using var client = await CreateClientAsync();

        using var response = await PostPaymentAsync(client, "key", new { });
        var errors = (await ReadJsonAsync(response)).GetProperty("errors");

        Assert.Equal(
            ["amount", "currency", "payment_token", "reference"],
            errors.EnumerateObject().Select(error => error.Name).Order());
    }

    [Fact]
    public async Task Merchants_cannot_see_each_other()
    {
        using var acme = await CreateClientAsync("acme");
        using var globex = await CreateClientAsync("globex");
        using var created = await PostPaymentAsync(acme, "key", PaymentRequest());

        using var get = await globex.GetAsync(created.Headers.Location, CancellationToken);
        using var list = await globex.GetAsync("/v1/payments", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal("application/problem+json", get.Content.Headers.ContentType?.MediaType);
        Assert.Empty((await ReadJsonAsync(list)).GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task Lists_every_payment_once_across_pages_newest_first()
    {
        using var client = await CreateClientAsync();
        for (var i = 0; i < 5; i++)
        {
            (await PostPaymentAsync(client, $"key-{i}", PaymentRequest())).EnsureSuccessStatusCode();
        }

        var ids = new List<Guid>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var query = cursor is null ? "limit=2" : $"limit=2&cursor={cursor}";
            using var response = await client.GetAsync($"/v1/payments?{query}", CancellationToken);
            var page = await ReadJsonAsync(response);
            ids.AddRange(page.GetProperty("data").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("next_cursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(5, ids.Distinct().Count());
        Assert.Equal(ids.Select(id => id.ToString()).OrderDescending(StringComparer.Ordinal), ids.Select(id => id.ToString()));
    }

    [Theory]
    [InlineData("status=pending", 1)]
    [InlineData("status=succeeded", 0)]
    public async Task Filters_by_status(string query, int expected)
    {
        using var client = await CreateClientAsync();
        (await PostPaymentAsync(client, "key", PaymentRequest())).EnsureSuccessStatusCode();

        using var response = await client.GetAsync($"/v1/payments?{query}", CancellationToken);

        Assert.Equal(expected, (await ReadJsonAsync(response)).GetProperty("data").GetArrayLength());
    }

    [Theory]
    [InlineData("status=unknown")]
    [InlineData("cursor=abc")]
    [InlineData("cursor=")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("limit=abc")]
    public async Task Rejects_invalid_queries(string query)
    {
        using var client = await CreateClientAsync();

        using var response = await client.GetAsync($"/v1/payments?{query}", CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static string Body(
        string amount = "100", string currency = "BRL", string token = "tok_success", string reference = "order-1") =>
        $$"""{"amount": {{amount}}, "currency": "{{currency}}", "payment_token": "{{token}}", "reference": "{{reference}}"}""";
}
