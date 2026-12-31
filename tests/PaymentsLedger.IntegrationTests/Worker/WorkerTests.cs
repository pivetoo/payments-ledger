using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using RabbitMQ.Client;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>Runs the whole worker against a real broker.</summary>
public sealed class WorkerTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private readonly RabbitMqFixture _rabbitMq = rabbitMq;

    [Fact]
    public async Task One_hundred_requests_with_one_key_make_one_payment_one_charge_and_one_journal()
    {
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri, new Dictionary<string, string>
        {
            ["Seed:Merchants:0:Name"] = "Globex",
            ["Seed:Merchants:0:ClientId"] = "globex",
            ["Seed:Merchants:0:ClientSecret"] = "test-secret",
            ["Seed:Merchants:0:FeeBps"] = "400"
        });
        await api.Services.SeedMerchantsAsync();
        using var client = await CreateApiClientAsync(api);
        await StartWorkerAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 100).Select(async _ =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/payments")
            {
                Content = JsonContent.Create(new
                {
                    amount = 10_000,
                    currency = "BRL",
                    payment_token = "tok_success",
                    reference = "order-1"
                })
            };
            request.Headers.Add("Idempotency-Key", "same-key");
            using var response = await client.SendAsync(request, CancellationToken);
            return response.StatusCode;
        }));

        Assert.All(responses, status =>
            Assert.Contains(status, new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict }));
        await using var context = CreateContext();
        var paymentId = (await context.Payments.AsNoTracking().SingleAsync(CancellationToken)).Id;
        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        Assert.Equal(1, Gateway.Submissions);
        Assert.Equal(1, await context.LedgerJournals.CountAsync(CancellationToken));
        var json = await client.GetFromJsonAsync<JsonElement>($"/v1/payments/{paymentId}", CancellationToken);
        Assert.Equal("succeeded", json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task No_event_is_lost_while_the_broker_is_down()
    {
        await StartWorkerAsync();
        var before = await CreatePaymentAsync();
        await WaitForStatusAsync(before.PaymentId, PaymentStatus.Succeeded);

        (Guid PaymentId, Guid MessageId) during;
        await _rabbitMq.StopBrokerAsync();
        try
        {
            during = await CreatePaymentAsync();
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken);
            Assert.Equal(PaymentStatus.Pending, (await GetPaymentAsync(during.PaymentId)).Status);
            Assert.False(await IsPublishedAsync(during.MessageId));
        }
        finally
        {
            await _rabbitMq.StartBrokerAsync();
        }

        await WaitForStatusAsync(during.PaymentId, PaymentStatus.Succeeded);
        Assert.Equal(2, Gateway.Submissions);
    }

    [Fact]
    public async Task An_event_that_reaches_no_queue_is_not_marked_as_published()
    {
        await StartWorkerAsync();
        var first = await CreatePaymentAsync();
        await WaitForStatusAsync(first.PaymentId, PaymentStatus.Succeeded);

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        await channel.QueueDeleteAsync(Topology.ChargeQueue, cancellationToken: CancellationToken);
        var second = await CreatePaymentAsync();

        await WaitForStatusAsync(second.PaymentId, PaymentStatus.Succeeded);
    }

    [Fact]
    public async Task A_message_delivered_twice_has_one_effect()
    {
        await StartWorkerAsync();
        var (paymentId, messageId) = await CreatePaymentAsync();
        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        var requests = Gateway.Requests.Length;

        await PublishAsync(messageId.ToString(), $$"""{"payment_id":"{{paymentId}}"}""");
        var next = await CreatePaymentAsync();
        await WaitForStatusAsync(next.PaymentId, PaymentStatus.Succeeded);
        await WaitUntilAsync(async () => await CountMessagesAsync(Topology.ChargeQueue) == 0, "empty queue");

        Assert.Equal(requests + 1, Gateway.Requests.Length);
        Assert.Equal(2, await CountInboxAsync());
        await using var context = CreateContext();
        Assert.Equal(2, await context.LedgerJournals.CountAsync(CancellationToken));
    }

    [Theory]
    [InlineData("not-a-guid", "{}")]
    [InlineData("01a2c9f0-7efc-7030-a985-f0c8270865e9", "not json")]
    [InlineData("01a2c9f0-7efc-7030-a985-f0c8270865e9", "{}")]
    [InlineData("01a2c9f0-7efc-7030-a985-f0c8270865e9", """{"payment_id":"01a2c9f0-7efc-7030-a985-f0c8270865e9"}""")]
    public async Task A_message_that_cannot_be_processed_is_set_aside(string messageId, string body)
    {
        await StartWorkerAsync();
        var first = await CreatePaymentAsync();
        await WaitForStatusAsync(first.PaymentId, PaymentStatus.Succeeded);

        await PublishAsync(messageId, body);

        await WaitUntilAsync(async () => await CountMessagesAsync(Topology.DeadLetterQueue) == 1, "dead letter");
        var next = await CreatePaymentAsync();
        await WaitForStatusAsync(next.PaymentId, PaymentStatus.Succeeded);
    }

    [Fact]
    public async Task Messages_that_always_fail_are_set_aside_and_do_not_stall_the_queue()
    {
        const int failing = 10; // As many as the consumer handles at once.
        for (var i = 0; i < failing; i++)
        {
            await MakePostingFailAsync((await CreatePaymentAsync()).PaymentId);
        }

        await StartWorkerAsync();
        var healthy = await CreatePaymentAsync();

        await WaitForStatusAsync(healthy.PaymentId, PaymentStatus.Succeeded);
        await WaitUntilAsync(
            async () => await CountMessagesAsync(Topology.DeadLetterQueue) == failing, "all failing messages set aside");
        // One submission and four lookups for each failing payment, and one submission for the healthy one.
        Assert.Equal((failing * 5) + 1, Gateway.Requests.Length);
    }

    [Fact]
    public async Task Expired_idempotency_keys_are_deleted()
    {
        await using (var context = CreateContext())
        {
            context.IdempotencyRecords.AddRange(
                CreateRecord("expired", DateTimeOffset.UtcNow.AddMinutes(-1)),
                CreateRecord("active", DateTimeOffset.UtcNow.AddMinutes(10)));
            await context.SaveChangesAsync(CancellationToken);
        }

        await StartWorkerAsync();

        await WaitUntilAsync(async () =>
        {
            await using var context = CreateContext();
            return await context.IdempotencyRecords.CountAsync(CancellationToken) == 1;
        }, "only the active key");
        await using var verification = CreateContext();
        Assert.Equal("active", (await verification.IdempotencyRecords.SingleAsync(CancellationToken)).Key);
    }

    private IdempotencyRecord CreateRecord(string key, DateTimeOffset expiresAt) => new()
    {
        MerchantId = MerchantId,
        Key = key,
        RequestHash = [1],
        ResponseStatus = 202,
        ResponseLocation = "/",
        ResponseBody = "{}",
        ExpiresAt = expiresAt
    };

    private static async Task<HttpClient> CreateApiClientAsync(ApiFactory api)
    {
        var client = api.CreateClient();
        using var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "globex",
                ["client_secret"] = "test-secret",
                ["scope"] = "payments:read payments:write"
            }), CancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", json.GetProperty("access_token").GetString());
        return client;
    }

    private async Task<bool> IsPublishedAsync(Guid messageId)
    {
        await using var context = CreateContext();
        return await context.OutboxMessages.AnyAsync(
            row => row.Id == messageId && row.PublishedAt != null, CancellationToken);
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(RabbitMqUri) }.CreateConnectionAsync(CancellationToken);

    private async Task PublishAsync(string messageId, string body)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(true, true), CancellationToken);
        await channel.BasicPublishAsync(Topology.Exchange, PaymentEvent.CreatedType, mandatory: true,
            new BasicProperties { MessageId = messageId }, Encoding.UTF8.GetBytes(body), CancellationToken);
    }

    private async Task<uint> CountMessagesAsync(string queue)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        return await channel.MessageCountAsync(queue, CancellationToken);
    }
}
