using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class IdempotencyTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    [Fact]
    public async Task One_hundred_concurrent_requests_with_the_same_key_create_one_payment()
    {
        using var client = await CreateClientAsync();

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 100).Select(_ => PostPaymentAsync(client, "same-key", PaymentRequest())));

        Assert.All(responses, response =>
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict }));
        var accepted = await Task.WhenAll(responses
            .Where(response => response.StatusCode == HttpStatusCode.Accepted)
            .Select(response => response.Content.ReadAsStringAsync(CancellationToken)));
        Assert.Single(accepted.Distinct());
        Assert.Equal(1, await CountPaymentsAsync());
    }

    /// <summary>
    /// Holds the first request in the middle of its transaction, so that the other 99 are guaranteed to
    /// arrive while it is still running. Without this, a fast first request could hide a missing lock.
    /// </summary>
    [Fact]
    public async Task Ninety_nine_requests_are_refused_while_the_first_is_still_running()
    {
        using var client = await CreateClientAsync();
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
        await context.Database.ExecuteSqlAsync($"LOCK TABLE payments IN SHARE MODE", CancellationToken);

        var requests = Enumerable.Range(0, 100)
            .Select(_ => PostPaymentAsync(client, "same-key", PaymentRequest())).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (requests.Count(request => request.IsCompleted) < 99 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, CancellationToken);
        }

        await transaction.RollbackAsync(CancellationToken);
        var responses = await Task.WhenAll(requests);

        Assert.Equal(99, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Accepted));
        Assert.Equal(1, await CountPaymentsAsync());
    }

    [Fact]
    public async Task Repeating_a_request_returns_the_stored_response()
    {
        using var client = await CreateClientAsync();

        using var first = await PostPaymentAsync(client, "key", PaymentRequest());
        using var second = await PostPaymentAsync(client, "key", PaymentRequest());

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(first.Content.Headers.ContentType, second.Content.Headers.ContentType);
        Assert.Equal(
            await first.Content.ReadAsStringAsync(CancellationToken),
            await second.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(1, await CountPaymentsAsync());
    }

    [Fact]
    public async Task Formatting_does_not_make_a_request_different()
    {
        using var client = await CreateClientAsync();
        const string reordered =
            """{ "reference":"order-1",   "payment_token":"tok_success", "currency":"BRL", "amount":10000 }""";

        using var first = await PostPaymentAsync(client, "key", PaymentRequest());
        using var second = await PostPaymentAsync(
            client, "key", new StringContent(reordered, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(first.Headers.Location, second.Headers.Location);
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_request_is_rejected()
    {
        using var client = await CreateClientAsync();
        (await PostPaymentAsync(client, "key", PaymentRequest())).EnsureSuccessStatusCode();

        using var response = await PostPaymentAsync(client, "key", PaymentRequest(amount: 10_001));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(1, await CountPaymentsAsync());
    }

    [Fact]
    public async Task A_request_still_running_makes_the_key_busy()
    {
        using var client = await CreateClientAsync();
        await using var context = CreateContext();
        var merchantId = await context.Merchants.Where(merchant => merchant.Name == "Acme")
            .Select(merchant => merchant.Id).SingleAsync(CancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({$"{merchantId}:key"}, 0))", CancellationToken);

        using var busy = await PostPaymentAsync(client, "key", PaymentRequest());
        await transaction.RollbackAsync(CancellationToken);
        using var retry = await PostPaymentAsync(client, "key", PaymentRequest());

        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
    }

    [Fact]
    public async Task Merchants_can_use_the_same_key()
    {
        using var acme = await CreateClientAsync("acme");
        using var globex = await CreateClientAsync("globex");

        using var first = await PostPaymentAsync(acme, "key", PaymentRequest());
        using var second = await PostPaymentAsync(globex, "key", PaymentRequest());

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.NotEqual(first.Headers.Location, second.Headers.Location);
    }

    [Fact]
    public async Task A_rejected_request_does_not_use_up_its_key()
    {
        using var client = await CreateClientAsync();

        using var rejected = await PostPaymentAsync(client, "key", PaymentRequest(amount: 0));
        using var corrected = await PostPaymentAsync(client, "key", PaymentRequest());

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, corrected.StatusCode);
    }

    [Fact]
    public async Task An_expired_key_creates_a_new_payment()
    {
        using var client = await CreateClientAsync();
        using var first = await PostPaymentAsync(client, "key", PaymentRequest());
        await using (var context = CreateContext())
        {
            var record = await context.IdempotencyRecords.AsNoTracking().SingleAsync(CancellationToken);
            Assert.Equal(DateTimeOffset.UtcNow.AddHours(24), record.ExpiresAt, TimeSpan.FromMinutes(5));
            await context.IdempotencyRecords.ExecuteUpdateAsync(
                update => update.SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)),
                CancellationToken);
        }

        using var second = await PostPaymentAsync(client, "key", PaymentRequest(amount: 500));

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.NotEqual(first.Headers.Location, second.Headers.Location);
        Assert.Equal(2, await CountPaymentsAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("chave-ção")]
    [InlineData("too-long")]
    public async Task Requires_a_valid_key(string? key)
    {
        key = key == "too-long" ? new string('k', 256) : key;
        using var client = await CreateClientAsync();

        using var response = await PostPaymentAsync(client, key, PaymentRequest());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await CountPaymentsAsync());
    }

    private async Task<int> CountPaymentsAsync()
    {
        await using var context = CreateContext();
        return await context.Payments.CountAsync(CancellationToken);
    }
}
