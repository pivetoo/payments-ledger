using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Webhooks;
using PaymentsLedger.Worker.Webhooks;

namespace PaymentsLedger.IntegrationTests.Worker;

public sealed class WebhookTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private const string Secret = "whsec_test";

    private WebhookReceiver _receiver = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _receiver = await WebhookReceiver.StartAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _receiver.DisposeAsync();
    }

    [Fact]
    public async Task The_merchant_is_told_about_every_final_result()
    {
        await AddEndpointAsync();
        await StartWorkerAsync();

        var (succeeded, _) = await CreatePaymentAsync();
        await WaitForReceivedAsync(1);
        var (failed, _) = await CreatePaymentAsync("tok_declined");
        await WaitForReceivedAsync(2);
        var (refunded, _) = await CreateRefundAsync(succeeded, 3_000);
        await WaitForReceivedAsync(3);
        // The gateway has less left than we think, so it declines the next refund.
        await RefundOutsideTheApiAsync(succeeded, 7_000);
        var (notRefunded, _) = await CreateRefundAsync(succeeded, 7_000);
        await WaitForReceivedAsync(4);

        var webhooks = _receiver.Received.ToArray();
        AssertWebhook(webhooks[0], "payment.succeeded", succeeded, "succeeded", 10_000);
        AssertWebhook(webhooks[1], "payment.failed", failed, "failed", 10_000);
        AssertWebhook(webhooks[2], "refund.succeeded", refunded, "succeeded", 3_000);
        AssertWebhook(webhooks[3], "refund.failed", notRefunded, "failed", 7_000);
        Assert.Equal("order-1", Data(webhooks[0]).GetProperty("reference").GetString());
        Assert.Equal(succeeded, Data(webhooks[2]).GetProperty("payment_id").GetGuid());
        await WaitUntilAsync(
            async () => (await GetDeliveriesAsync()).Count(row => row.Status == DeliveryStatus.Delivered) == 4,
            "all delivered");
        Assert.Equal(0u, await CountMessagesAsync(Topology.WebhookDeadLetterQueue));
    }

    [Fact]
    public async Task Creates_one_delivery_per_active_endpoint_of_the_merchant()
    {
        var first = await AddEndpointAsync("/one");
        var second = await AddEndpointAsync("/two");
        await AddEndpointAsync("/inactive", active: false);
        await AddEndpointAsync("/other", merchantId: await AddMerchantAsync());

        await PlanAsync(BuildWorker(), await CreateFinalEventAsync());

        Assert.Equal(
            new[] { first, second }.Order(), (await GetDeliveriesAsync()).Select(row => row.EndpointId).Order());
    }

    [Fact]
    public async Task A_repeated_event_does_not_repeat_the_delivery()
    {
        await AddEndpointAsync("/one");
        await AddEndpointAsync("/two");
        var message = await CreateFinalEventAsync();
        var worker = BuildWorker();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PlanAsync(worker, message)));
        await DispatchAsync(worker);
        await PlanAsync(worker, message);
        await DispatchAsync(worker);

        Assert.Equal(2, _receiver.Received.Count);
        Assert.Equal(2, (await GetDeliveriesAsync()).Length);
    }

    [Fact]
    public async Task Every_attempt_has_the_same_body_and_a_new_signature()
    {
        await AddDeliveryAsync();
        RespondWith(500);
        var worker = BuildWorker();
        var start = DateTimeOffset.UtcNow;

        await DispatchAsync(worker);
        await Task.Delay(1_100, CancellationToken); // The signature's time is in seconds.
        await MakeDueAsync();
        await DispatchAsync(worker);

        var attempts = _receiver.Received.ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Equal(attempts[0].Body, attempts[1].Body);
        Assert.NotEqual(attempts[0].Signature, attempts[1].Signature);
        Assert.All(attempts, attempt =>
        {
            Assert.True(IsSigned(attempt));
            Assert.False(WebhookSignature.IsValid(attempt.Signature, attempt.Body, "other", DateTimeOffset.UtcNow));
            Assert.StartsWith("application/json", attempt.ContentType);
            Assert.InRange(
                long.Parse(attempt.Signature.Split(',')[0][2..]),
                start.ToUnixTimeSeconds(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        });
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    [InlineData(302)]
    [InlineData(307)]
    public async Task Other_answers_are_tried_again_and_redirects_are_not_followed(int code)
    {
        await AddDeliveryAsync();
        _receiver.Respond = context =>
        {
            context.Response.StatusCode = code;
            context.Response.Headers.Location = "/elsewhere";
            return Task.CompletedTask;
        };
        var before = DateTimeOffset.UtcNow;

        await DispatchAsync(BuildWorker());

        Assert.Equal("/hooks", Assert.Single(_receiver.Received).Path);
        var delivery = Assert.Single(await GetDeliveriesAsync());
        Assert.Equal((DeliveryStatus.Pending, 1, code), (delivery.Status, delivery.Attempts, delivery.LastResponseCode));
        Assert.InRange(
            delivery.NextAttemptAt!.Value, before.AddSeconds(60), DateTimeOffset.UtcNow.AddSeconds(66));
    }

    [Fact]
    public async Task A_merchant_that_does_not_answer_counts_as_a_failed_attempt()
    {
        await AddDeliveryAsync();
        _receiver.Respond = context => Task.Delay(Timeout.Infinite, context.RequestAborted);

        await DispatchAsync(BuildWorker(new Dictionary<string, string?> { ["Worker:WebhookTimeout"] = "00:00:00.300" }));

        var delivery = Assert.Single(await GetDeliveriesAsync());
        Assert.Equal((DeliveryStatus.Pending, 1, null), (delivery.Status, delivery.Attempts, delivery.LastResponseCode));
    }

    [Fact]
    public async Task Gives_up_after_eight_attempts_and_a_manual_retry_makes_one_more()
    {
        var id = await AddDeliveryAsync();
        RespondWith(500);
        var worker = BuildWorker();

        for (var i = 0; i < 9; i++)
        {
            await DispatchAsync(worker);
            await MakeDueAsync();
        }

        Assert.Equal(8, _receiver.Received.Count);
        Assert.Equal(DeliveryStatus.Failed, (await GetDeliveriesAsync()).Single().Status);

        await RetryAsync(id);
        await DispatchAsync(worker);
        await MakeDueAsync();
        await DispatchAsync(worker);

        Assert.Equal(9, _receiver.Received.Count);
        var delivery = (await GetDeliveriesAsync()).Single();
        Assert.Equal((DeliveryStatus.Failed, 9), (delivery.Status, delivery.Attempts));
    }

    [Fact]
    public async Task No_transaction_is_open_while_sending()
    {
        await AddDeliveryAsync();
        var rowWasFree = false;
        _receiver.Respond = async _ =>
        {
            await using var context = CreateContext();
            var rows = await context.Database
                .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM webhook_deliveries FOR UPDATE SKIP LOCKED").ToListAsync();
            rowWasFree = rows.Count == 1;
        };

        await DispatchAsync(BuildWorker());

        Assert.True(rowWasFree);
    }

    [Fact]
    public async Task A_delivery_interrupted_by_a_crash_is_sent_by_another_worker()
    {
        await AddDeliveryAsync();
        var arrived = new TaskCompletionSource();
        _receiver.Respond = context =>
        {
            arrived.TrySetResult();
            return Task.Delay(Timeout.Infinite, context.RequestAborted);
        };
        var crashing = await StartWorkerAsync();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken);
        await crashing.StopAsync(CancellationToken);
        RespondWith(200);
        var next = BuildWorker();

        // Still claimed, because the next worker cannot know that the first one is gone.
        await DispatchAsync(next);
        Assert.Single(_receiver.Received);

        await MakeDueAsync();
        await DispatchAsync(next);

        Assert.Equal(2, _receiver.Received.Count);
        var delivery = Assert.Single(await GetDeliveriesAsync());
        Assert.Equal((DeliveryStatus.Delivered, 1), (delivery.Status, delivery.Attempts));
    }

    [Fact]
    public async Task An_event_handled_while_the_worker_was_down_is_delivered_later()
    {
        await AddEndpointAsync();
        await CreateFinalEventAsync();

        await StartWorkerAsync();

        await WaitForReceivedAsync(1);
    }

    [Fact]
    public async Task A_late_answer_does_not_replace_the_result_of_a_newer_attempt()
    {
        await AddDeliveryAsync();
        var arrived = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _receiver.Respond = async context =>
        {
            context.Response.StatusCode = 500;
            arrived.TrySetResult();
            await release.Task;
        };
        var slow = DispatchAsync(BuildWorker());
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken);
        RespondWith(200);
        await MakeDueAsync();
        await DispatchAsync(BuildWorker());

        release.SetResult();
        await slow;

        var delivery = Assert.Single(await GetDeliveriesAsync());
        Assert.Equal((DeliveryStatus.Delivered, 1, 200), (delivery.Status, delivery.Attempts, delivery.LastResponseCode));
    }

    [Fact]
    public async Task Several_workers_do_not_send_the_same_delivery()
    {
        var endpointId = await AddEndpointAsync();
        for (var i = 0; i < 20; i++)
        {
            await AddDeliveryAsync(endpointId);
        }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            var worker = BuildWorker();
            for (var i = 0; i < 4; i++)
            {
                await DispatchAsync(worker);
            }
        }));

        Assert.Equal(20, _receiver.Received.Count);
        Assert.All(await GetDeliveriesAsync(), row => Assert.Equal((DeliveryStatus.Delivered, 1), (row.Status, row.Attempts)));
    }

    [Fact]
    public async Task A_slow_endpoint_does_not_hold_up_the_others_of_the_same_merchant()
    {
        await AddSlowDeliveriesAsync(endpoints: 1, deliveriesEach: 60);

        _receiver.Respond = context => context.Request.Path == "/slow"
            ? Task.Delay(Timeout.Infinite, context.RequestAborted)
            : Task.CompletedTask;
        await StartWorkerAsync();
        await WaitForReceivedAsync(5);

        await AddDeliveryAsync(await AddEndpointAsync("/fast"));

        await WaitUntilAsync(() => Task.FromResult(_receiver.Received.Any(row => row.Path == "/fast")), "fast delivery");
        Assert.Equal(5, _receiver.Received.Count(row => row.Path == "/slow"));
    }

    [Fact]
    public async Task A_merchant_with_many_slow_endpoints_does_not_hold_up_other_merchants()
    {
        await AddSlowDeliveriesAsync(endpoints: 60, deliveriesEach: 5);
        _receiver.Respond = context => context.Request.Path == "/slow"
            ? Task.Delay(Timeout.Infinite, context.RequestAborted)
            : Task.CompletedTask;
        await StartWorkerAsync();
        await WaitForReceivedAsync(5);

        await AddDeliveryAsync(await AddEndpointAsync("/fast", merchantId: await AddMerchantAsync()));

        await WaitUntilAsync(() => Task.FromResult(_receiver.Received.Any(row => row.Path == "/fast")), "fast delivery");
        Assert.InRange(_receiver.Received.Count(row => row.Path == "/slow"), 5, 10);
    }

    [Fact]
    public async Task A_delivery_is_sent_again_if_the_worker_dies_before_saving_the_answer()
    {
        await AddDeliveryAsync();
        var crash = new FailWhenSavingAnswers();

        await DispatchAsync(BuildWorker(configure: services => services.ConfigureDbContext<PaymentsDbContext>(
            options => options.AddInterceptors(crash))));
        Assert.Equal(0, Assert.Single(await GetDeliveriesAsync()).Attempts);
        await MakeDueAsync();
        await DispatchAsync(BuildWorker());

        Assert.Equal(2, _receiver.Received.Count);
        Assert.Equal(DeliveryStatus.Delivered, Assert.Single(await GetDeliveriesAsync()).Status);
    }

    [Fact]
    public async Task Retries_are_spread_out()
    {
        var endpointId = await AddEndpointAsync();
        for (var i = 0; i < 5; i++)
        {
            await AddDeliveryAsync(endpointId);
        }

        RespondWith(500);
        await DispatchAsync(BuildWorker());

        // Without jitter they would all be within the time it takes to send five requests.
        var next = (await GetDeliveriesAsync()).Select(row => row.NextAttemptAt!.Value).ToArray();
        Assert.True(next.Max() - next.Min() > TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task Logs_contain_neither_the_url_nor_the_secret()
    {
        await AddDeliveryAsync(await AddEndpointAsync("/token-in-path"));
        await AddDeliveryAsync(await AddEndpointAsync(url: "http://127.0.0.1:1/token-in-path"));
        var logs = new LogRecorder();

        await DispatchAsync(BuildWorker(configure: services => services.AddLogging(
            logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)
                // Parameter values are not logged, but the statements are noise here.
                .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning))));

        Assert.Single(_receiver.Received);
        Assert.Contains(logs.Lines, line => line.Contains("got no answer"));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("token-in-path") || line.Contains(Secret));
    }

    [Fact]
    public async Task Inactive_endpoints_receive_nothing()
    {
        await AddDeliveryAsync(await AddEndpointAsync(active: false));

        await DispatchAsync(BuildWorker());

        Assert.Empty(_receiver.Received);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task Outside_development_neither_http_nor_internal_addresses_are_contacted(string scheme)
    {
        // Sees a connection even if the TLS handshake fails.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await AddDeliveryAsync(await AddEndpointAsync(url: $"{scheme}://127.0.0.1:{port}/"));

        await DispatchAsync(BuildWorker(
            new Dictionary<string, string?> { ["Worker:WebhookTimeout"] = "00:00:02" }, environment: "Production"));

        Assert.False(listener.Pending());
        var delivery = Assert.Single(await GetDeliveriesAsync());
        Assert.Equal((DeliveryStatus.Pending, 1, null), (delivery.Status, delivery.Attempts, delivery.LastResponseCode));
    }

    [Fact]
    public async Task A_secret_that_cannot_be_read_does_not_use_up_attempts_or_stop_the_others()
    {
        await AddDeliveryAsync(await AddEndpointAsync(
            "/broken", key: Convert.ToBase64String(new byte[32])));
        await AddDeliveryAsync();

        await DispatchAsync(BuildWorker());

        Assert.Equal("/hooks", Assert.Single(_receiver.Received).Path);
        Assert.Equal([(DeliveryStatus.Pending, 0), (DeliveryStatus.Delivered, 1)],
            (await GetDeliveriesAsync()).Select(row => (row.Status, row.Attempts)));
    }

    [Fact]
    public void The_worker_does_not_start_without_the_encryption_key()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => BuildWorker(new Dictionary<string, string?> { ["Webhooks:EncryptionKey"] = "" }));

        Assert.Contains("Webhooks:EncryptionKey", exception.Message);
    }

    private async Task AddSlowDeliveriesAsync(int endpoints, int deliveriesEach)
    {
        for (var i = 0; i < endpoints; i++)
        {
            var endpointId = await AddEndpointAsync("/slow");
            for (var j = 0; j < deliveriesEach; j++)
            {
                await AddDeliveryAsync(endpointId);
            }
        }
    }

    private void RespondWith(int code) => _receiver.Respond = context =>
    {
        context.Response.StatusCode = code;
        return Task.CompletedTask;
    };

    private static JsonElement Data(ReceivedWebhook webhook) =>
        JsonSerializer.Deserialize<JsonElement>(webhook.Body).GetProperty("data");

    private static bool IsSigned(ReceivedWebhook webhook) =>
        WebhookSignature.IsValid(webhook.Signature, webhook.Body, Secret, DateTimeOffset.UtcNow);

    private static void AssertWebhook(ReceivedWebhook webhook, string type, Guid id, string status, long amount)
    {
        Assert.True(IsSigned(webhook));
        var json = JsonSerializer.Deserialize<JsonElement>(webhook.Body);
        Assert.Equal(type, json.GetProperty("type").GetString());
        Assert.NotEqual(Guid.Empty, json.GetProperty("id").GetGuid());
        Assert.InRange(
            json.GetProperty("created_at").GetDateTimeOffset(),
            DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow);
        var data = json.GetProperty("data");
        Assert.Equal(id, data.GetProperty("id").GetGuid());
        Assert.Equal(status, data.GetProperty("status").GetString());
        Assert.Equal(amount, data.GetProperty("amount").GetInt64());
        Assert.Equal("BRL", data.GetProperty("currency").GetString());
    }

    private Task WaitForReceivedAsync(int count) =>
        WaitUntilAsync(() => Task.FromResult(_receiver.Received.Count >= count), $"{count} webhooks");

    /// <summary>Sends everything that is due now and waits for it.</summary>
    private static Task DispatchAsync(IHost worker) =>
        worker.Services.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken);

    private static async Task PlanAsync(IHost worker, (Guid MessageId, Guid PaymentId) message)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WebhookPlanner>()
            .ProcessAsync(message.MessageId, message.PaymentId, CancellationToken);
    }

    /// <summary>A payment that succeeded, with its event still waiting in the outbox.</summary>
    private async Task<(Guid MessageId, Guid PaymentId)> CreateFinalEventAsync()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        await using var context = CreateContext();
        var message = await context.OutboxMessages.SingleAsync(
            row => row.Type == PaymentEvent.SucceededType, CancellationToken);
        return (message.Id, paymentId);
    }

    private async Task<Guid> AddMerchantAsync()
    {
        await using var context = CreateContext();
        var merchant = new Merchant(Guid.CreateVersion7(), "Globex", feeBps: 250);
        context.Merchants.Add(merchant);
        await context.SaveChangesAsync(CancellationToken);
        return merchant.Id;
    }

    private async Task<Guid> AddEndpointAsync(
        string path = "/hooks", bool active = true, Guid? merchantId = null, string? url = null, string? key = null)
    {
        var id = Guid.CreateVersion7();
        var secret = new SecretProtector(key ?? ApiFactory.WebhookEncryptionKey).Encrypt(Secret, id);
        await using var context = CreateContext();
        context.WebhookEndpoints.Add(new WebhookEndpoint(
            id, merchantId ?? MerchantId, url ?? _receiver.BaseUrl + path, secret, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync(CancellationToken);
        await context.WebhookEndpoints.Where(row => row.Id == id).ExecuteUpdateAsync(
            set => set.SetProperty(row => row.Active, active), CancellationToken);
        return id;
    }

    private async Task<Guid> AddDeliveryAsync(Guid? endpointId = null)
    {
        var id = endpointId ?? await AddEndpointAsync();
        await using var context = CreateContext();
        var delivery = WebhookDelivery.Create(
            id, Guid.CreateVersion7(), "payment.succeeded", """{"id":"é"}""", DateTimeOffset.UtcNow);
        context.WebhookDeliveries.Add(delivery);
        await context.SaveChangesAsync(CancellationToken);
        return delivery.Id;
    }

    /// <summary>Moves the clock forward for pending deliveries, past their wait or an abandoned claim.</summary>
    private async Task MakeDueAsync()
    {
        await using var context = CreateContext();
        await context.WebhookDeliveries.Where(row => row.Status == DeliveryStatus.Pending).ExecuteUpdateAsync(
            set => set.SetProperty(row => row.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1)), CancellationToken);
    }

    private async Task RetryAsync(Guid id)
    {
        await using var context = CreateContext();
        (await context.WebhookDeliveries.SingleAsync(row => row.Id == id, CancellationToken))
            .Retry(DateTimeOffset.UtcNow);
        await context.SaveChangesAsync(CancellationToken);
    }

    private async Task<WebhookDelivery[]> GetDeliveriesAsync()
    {
        await using var context = CreateContext();
        return await context.WebhookDeliveries.AsNoTracking().OrderBy(row => row.CreatedAt).ToArrayAsync(CancellationToken);
    }

    /// <summary>Lets the claim be saved and fails the next save, which has the merchant's answer.</summary>
    private sealed class FailWhenSavingAnswers : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _saves) == 1
                ? ValueTask.FromResult(result)
                : throw new InvalidOperationException("Simulated crash.");
    }

    private sealed class LogRecorder : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Lines.Enqueue(state.ToString()!);
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
