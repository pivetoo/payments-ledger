using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Telemetry;
using PaymentsLedger.Infrastructure.Webhooks;
using PaymentsLedger.Worker.Monitoring;
using PaymentsLedger.Worker.Webhooks;

namespace PaymentsLedger.IntegrationTests.Worker;

public sealed class MetricsTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private const string Open = "payments_ledger.operations.open";
    private const string OldestAge = "payments_ledger.operations.oldest_processing_age";
    private const string OutboxLag = "payments_ledger.outbox.lag";
    private const string Unbalanced = "payments_ledger.ledger.unbalanced_journals";
    private const string Finished = "payments_ledger.operations.finished";
    private const string Duration = "payments_ledger.operation.duration";
    private const string WebhookAttempts = "payments_ledger.webhook.attempts";

    [Fact]
    public async Task Finished_operations_are_counted_once_with_their_duration()
    {
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        var (succeeded, message) = await CreatePaymentAsync();
        var (declined, declinedMessage) = await CreatePaymentAsync("tok_declined");
        await BackdateAsync(succeeded, TimeSpan.FromSeconds(30));

        await ProcessAsync(worker, message, succeeded);
        await ProcessAsync(worker, message, succeeded);
        await ProcessAsync(worker, Guid.CreateVersion7(), succeeded);
        await ProcessAsync(worker, declinedMessage, declined);
        var (refundId, refundMessage) = await CreateRefundAsync(succeeded, 3_000);
        await ProcessRefundAsync(worker, refundMessage, refundId);

        Assert.Equal(1, metrics.Sum(Finished, "payment", "succeeded"));
        Assert.Equal(1, metrics.Sum(Finished, "payment", "failed"));
        Assert.Equal(1, metrics.Sum(Finished, "refund", "succeeded"));
        Assert.Equal(0, metrics.Sum(Finished, "refund", "failed"));
        Assert.InRange(Assert.Single(metrics.Values(Duration, "payment", "succeeded")), 30, 60);
        Assert.InRange(Assert.Single(metrics.Values(Duration, "refund", "succeeded")), 0, 10);
    }

    [Fact]
    public async Task A_result_that_is_not_committed_is_not_counted()
    {
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        var (paymentId, message) = await CreatePaymentAsync();
        await MakePostingFailAsync(paymentId);

        await Assert.ThrowsAsync<DbUpdateException>(() => ProcessAsync(worker, message, paymentId));

        Assert.Equal(0, metrics.Sum(Finished, "payment", "succeeded"));
        Assert.Empty(metrics.Values(Duration, "payment", "succeeded"));
    }

    [Fact]
    public async Task Open_operations_and_their_age_come_from_the_database()
    {
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        var (processing, message) = await CreatePaymentAsync();
        await ProcessAsync(worker, message, processing);
        await BackdateAsync(processing, TimeSpan.FromMinutes(10));
        await CreatePaymentAsync();
        await CreatePaymentAsync();
        await using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE outbox_messages SET created_at = now() - interval '5 minutes', published_at = CASE WHEN id = {message} THEN now() END",
                CancellationToken);
        }

        await RefreshAsync(worker);

        Assert.Equal(1, metrics.Gauge(Open, "payment", "processing"));
        Assert.Equal(2, metrics.Gauge(Open, "payment", "pending"));
        Assert.Equal(0, metrics.Gauge(Open, "refund", "processing"));
        Assert.Equal(0, metrics.Gauge(Open, "refund", "pending"));
        Assert.InRange(metrics.Gauge(OldestAge, "payment")!.Value, 600, 660);
        Assert.Equal(0, metrics.Gauge(OldestAge, "refund"));
        Assert.InRange(metrics.Gauge(OutboxLag)!.Value, 300, 360);
    }

    [Fact]
    public async Task Ages_are_zero_when_nothing_is_waiting()
    {
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);

        await RefreshAsync(worker);

        Assert.Equal(0, metrics.Gauge(OldestAge, "payment"));
        Assert.Equal(0, metrics.Gauge(OutboxLag));
        Assert.Equal(0, metrics.Gauge(Unbalanced));
    }

    [Fact]
    public async Task Refunds_in_processing_are_measured_too()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        var (refundId, message) = await CreateRefundAsync(paymentId, 3_000);
        await ProcessRefundAsync(worker, message, refundId);
        await using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE refunds SET created_at = now() - interval '20 minutes'", CancellationToken);
        }

        await RefreshAsync(worker);

        Assert.Equal(1, metrics.Gauge(Open, "refund", "processing"));
        Assert.InRange(metrics.Gauge(OldestAge, "refund")!.Value, 1200, 1260);
    }

    [Fact]
    public async Task Journals_that_do_not_balance_are_found()
    {
        await CreateSucceededPaymentAsync();
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        // Only someone who turns the triggers off can do this.
        await using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                """
                SET session_replication_role = replica;
                INSERT INTO ledger_journals (id, event_type, source_id, occurred_at, created_in_transaction)
                SELECT uuidv7(), 'payment_succeeded', uuidv7(), now(), pg_current_xact_id() FROM generate_series(1, 2);
                INSERT INTO ledger_entries (id, journal_id, account_id, direction, amount, currency)
                SELECT uuidv7(), (SELECT id FROM ledger_journals ORDER BY id DESC LIMIT 1), id, 'debit', 5, currency
                FROM ledger_accounts LIMIT 1;
                RESET session_replication_role;
                """, CancellationToken);
        }

        await RefreshAsync(worker);

        // One journal has only a debit and the other one has no entries.
        Assert.Equal(2, metrics.Gauge(Unbalanced));
    }

    [Fact]
    public async Task Values_that_can_no_longer_be_read_disappear()
    {
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        await RefreshAsync(worker);
        Assert.NotNull(metrics.Gauge(OutboxLag));
        await using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlAsync(
                $"ALTER TABLE outbox_messages RENAME TO unavailable_messages", CancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"ALTER TABLE ledger_entries RENAME TO unavailable_entries", CancellationToken);
        }

        await RefreshAsync(worker);

        Assert.Null(metrics.Gauge(OutboxLag));
        Assert.Null(metrics.Gauge(Open, "payment", "pending"));
        Assert.Null(metrics.Gauge(Unbalanced));
    }

    [Fact]
    public async Task Webhook_attempts_are_counted_by_result()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        var worker = BuildWorker();
        using var metrics = new Metrics(worker);
        await AddDeliveryAsync(receiver.BaseUrl, attempts: 0);
        await DispatchAsync(worker);
        receiver.Respond = context =>
        {
            context.Response.StatusCode = 500;
            return Task.CompletedTask;
        };
        await AddDeliveryAsync(receiver.BaseUrl, attempts: 0);
        await AddDeliveryAsync(receiver.BaseUrl, attempts: 7);
        await DispatchAsync(worker);

        Assert.Equal(1, metrics.Sum(WebhookAttempts, result: "delivered"));
        Assert.Equal(1, metrics.Sum(WebhookAttempts, result: "retrying"));
        Assert.Equal(1, metrics.Sum(WebhookAttempts, result: "failed"));
    }

    [Fact]
    public async Task Counters_start_at_zero_and_reach_OpenTelemetry()
    {
        var exported = new List<Metric>();
        var worker = BuildWorker(configure: services =>
            services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(new BaseExportingMetricReader(new MetricCollector(exported)))));

        await worker.StartAsync(CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(Names().Contains(Unbalanced)), "the exported metrics");

        Assert.Superset(new HashSet<string> { Finished, WebhookAttempts, Open, OldestAge, OutboxLag }, Names());

        HashSet<string> Names()
        {
            exported.Clear();
            worker.Services.GetRequiredService<MeterProvider>().ForceFlush();
            return [.. exported.Select(metric => metric.Name)];
        }
    }

    private static Task RefreshAsync(IHost worker) =>
        worker.Services.GetRequiredService<StateMonitor>().RunOnceAsync(CancellationToken);

    private static Task DispatchAsync(IHost worker) =>
        worker.Services.GetRequiredService<WebhookDispatcher>().RunOnceAsync(CancellationToken);

    private async Task BackdateAsync(Guid paymentId, TimeSpan age)
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlAsync(
            $"UPDATE payments SET created_at = now() - {age} WHERE id = {paymentId}", CancellationToken);
    }

    private async Task AddDeliveryAsync(string url, int attempts)
    {
        await using var context = CreateContext();
        var endpointId = Guid.CreateVersion7();
        var secret = new SecretProtector(ApiFactory.WebhookEncryptionKey).Encrypt("whsec_test", endpointId);
        var endpoint = new WebhookEndpoint(endpointId, MerchantId, url, secret, DateTimeOffset.UtcNow);
        var delivery = WebhookDelivery.Create(
            endpointId, Guid.CreateVersion7(), "payment.succeeded", "{}", DateTimeOffset.UtcNow);
        context.AddRange(endpoint, delivery);
        await context.SaveChangesAsync(CancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"UPDATE webhook_deliveries SET attempts = {attempts} WHERE id = {delivery.Id}", CancellationToken);
    }

    private sealed class MetricCollector(List<Metric> exported) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                exported.Add(metric);
            }

            return ExportResult.Success;
        }
    }

    /// <summary>Listens only to the metrics of one worker.</summary>
    private sealed class Metrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)> _measurements = new();

        public Metrics(IHost worker)
        {
            worker.Services.GetRequiredService<StateMonitor>();
            worker.Services.GetRequiredService<PaymentMetrics>();
            var factory = worker.Services.GetRequiredService<IMeterFactory>();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "PaymentsLedger" && instrument.Meter.Scope == factory)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();

        public double[] Values(string name, string? operation = null, string? status = null, string? result = null) =>
            [.. _measurements.Where(row => row.Name == name && Has(row.Tags, "operation", operation)
                && Has(row.Tags, "status", status) && Has(row.Tags, "result", result)).Select(row => row.Value)];

        public double Sum(string name, string? operation = null, string? status = null, string? result = null) =>
            Values(name, operation, status, result).Sum();

        /// <summary>The value right now, or null if there is none.</summary>
        public double? Gauge(string name, string? operation = null, string? status = null)
        {
            _measurements.Clear();
            _listener.RecordObservableInstruments();
            return Values(name, operation, status) is [var value] ? value : null;
        }

        private static bool Has(Dictionary<string, object?> tags, string key, string? expected) =>
            expected is null ? !tags.ContainsKey(key) : tags.GetValueOrDefault(key) as string == expected;

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            _measurements.Enqueue((instrument.Name, value, new Dictionary<string, object?>(tags.ToArray())));
    }
}
