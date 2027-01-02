using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Worker.Monitoring;

/// <summary>
/// Reads from the database what no single process knows: how much is waiting, for how long, and whether the ledger
/// balances. Every worker reports the same values. A value that cannot be read is left out, because an old one or
/// a zero would look healthy.
/// </summary>
public sealed class StateMonitor : BackgroundService
{
    private const string Payment = "payment";
    private const string Refund = "refund";

    private static readonly TimeSpan LedgerCheckTimeout = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly WorkerOptions _options;
    private readonly ILogger<StateMonitor> _logger;

    private volatile Snapshot? _snapshot;
    private volatile LedgerCheck? _ledgerCheck;

    public StateMonitor(
        IServiceScopeFactory scopeFactory, TimeProvider timeProvider, WorkerOptions options,
        IMeterFactory meterFactory, ILogger<StateMonitor> logger)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _options = options;
        _logger = logger;

        var meter = meterFactory.Create(PaymentMetrics.MeterName);
        meter.CreateObservableGauge(
            "payments_ledger.operations.open", ObserveOpen,
            description: "Payments and refunds without a final status.");
        meter.CreateObservableGauge(
            "payments_ledger.operations.oldest_processing_age", ObserveOldest, unit: "s",
            description: "Age of the oldest payment and refund waiting for an answer from the gateway.");
        meter.CreateObservableGauge(
            "payments_ledger.outbox.lag", ObserveOutboxLag, unit: "s",
            description: "Age of the oldest event that was not published.");
        meter.CreateObservableGauge(
            "payments_ledger.ledger.unbalanced_journals", ObserveUnbalanced,
            description: "Journals whose debits and credits differ. Always zero.");
    }

    private sealed record Snapshot(
        long PendingPayments, long ProcessingPayments, long PendingRefunds, long ProcessingRefunds,
        double OldestPaymentAge, double OldestRefundAge, double OutboxLag);

    private sealed record LedgerCheck(long UnbalancedJournals);

    private sealed record State(
        long PendingPayments, long ProcessingPayments, long PendingRefunds, long ProcessingRefunds,
        DateTimeOffset? OldestPayment, DateTimeOffset? OldestRefund, DateTimeOffset? OldestEvent);

    /// <summary>Reads everything once.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await RefreshStateAsync(cancellationToken);
        await CheckLedgerAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RepeatAsync(RefreshStateAsync, _options.MetricsInterval, stoppingToken),
        // On its own, because it gets slower as the ledger grows.
        RepeatAsync(CheckLedgerAsync, _options.LedgerCheckInterval, stoppingToken));

    private static async Task RepeatAsync(
        Func<CancellationToken, Task> read, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);

        do
        {
            await read(cancellationToken);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private async Task RefreshStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            // Partial indexes cover only the rows without a final status, so this does not slow down with time.
            var state = await context.Database.SqlQuery<State>(
                $"""
                SELECT
                    (SELECT count(*) FROM payments WHERE status = 'pending') AS pending_payments,
                    (SELECT count(*) FROM payments WHERE status = 'processing') AS processing_payments,
                    (SELECT count(*) FROM refunds WHERE status = 'pending') AS pending_refunds,
                    (SELECT count(*) FROM refunds WHERE status = 'processing') AS processing_refunds,
                    (SELECT min(created_at) FROM payments WHERE status = 'processing') AS oldest_payment,
                    (SELECT min(created_at) FROM refunds WHERE status = 'processing') AS oldest_refund,
                    (SELECT min(created_at) FROM outbox_messages WHERE published_at IS NULL) AS oldest_event
                """).SingleAsync(cancellationToken);
            var now = _timeProvider.GetUtcNow();

            _snapshot = new Snapshot(
                state.PendingPayments, state.ProcessingPayments, state.PendingRefunds, state.ProcessingRefunds,
                GetAge(state.OldestPayment), GetAge(state.OldestRefund), GetAge(state.OldestEvent));

            double GetAge(DateTimeOffset? since) =>
                since is { } value ? Math.Max(0, (now - value).TotalSeconds) : 0;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _snapshot = null;
            _logger.LogWarning(exception, "The metrics about waiting work could not be read");
        }
    }

    private async Task CheckLedgerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            context.Database.SetCommandTimeout(LedgerCheckTimeout);

            // The triggers already prevent this. Reading the entries proves it, even if someone turned them off.
            var unbalanced = await context.Database.SqlQuery<long>(
                $"""
                SELECT count(DISTINCT id) AS "Value" FROM (
                    SELECT journal.id
                    FROM ledger_journals AS journal
                    LEFT JOIN ledger_entries AS entry ON entry.journal_id = journal.id
                    GROUP BY journal.id, entry.currency
                    HAVING sum(CASE entry.direction WHEN 'debit' THEN entry.amount ELSE -entry.amount END)
                        IS DISTINCT FROM 0) AS unbalanced
                """).SingleAsync(cancellationToken);

            _ledgerCheck = new LedgerCheck(unbalanced);

            if (unbalanced > 0)
            {
                _logger.LogError("{Count} journals do not balance", unbalanced);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ledgerCheck = null;
            _logger.LogWarning(exception, "The ledger could not be checked");
        }
    }

    private IEnumerable<Measurement<long>> ObserveOpen() => _snapshot is not { } snapshot ? [] :
    [
        Measure(snapshot.PendingPayments, Payment, "pending"),
        Measure(snapshot.ProcessingPayments, Payment, "processing"),
        Measure(snapshot.PendingRefunds, Refund, "pending"),
        Measure(snapshot.ProcessingRefunds, Refund, "processing")
    ];

    private IEnumerable<Measurement<double>> ObserveOldest() => _snapshot is not { } snapshot ? [] :
    [
        new(snapshot.OldestPaymentAge, new KeyValuePair<string, object?>("operation", Payment)),
        new(snapshot.OldestRefundAge, new KeyValuePair<string, object?>("operation", Refund))
    ];

    private IEnumerable<Measurement<double>> ObserveOutboxLag() =>
        _snapshot is { } snapshot ? [new(snapshot.OutboxLag)] : [];

    private IEnumerable<Measurement<long>> ObserveUnbalanced() =>
        _ledgerCheck is { } check ? [new(check.UnbalancedJournals)] : [];

    private static Measurement<long> Measure(long value, string operation, string status) =>
        new(value, new("operation", operation), new("status", status));
}
