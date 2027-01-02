using System.Diagnostics.Metrics;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Webhooks;

namespace PaymentsLedger.Infrastructure.Telemetry;

/// <summary>Counts what this process finished. What is still waiting is read from the database instead.</summary>
public sealed class PaymentMetrics
{
    public const string MeterName = "PaymentsLedger";

    private const string Payment = "payment";
    private const string Refund = "refund";
    private const string Succeeded = "succeeded";
    private const string Failed = "failed";
    private const string Delivered = "delivered";
    private const string Retrying = "retrying";

    private readonly Counter<long> _finished;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _webhookAttempts;

    public PaymentMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);

        _finished = meter.CreateCounter<long>(
            "payments_ledger.operations.finished", description: "Payments and refunds that got their final status.");
        _duration = meter.CreateHistogram(
            "payments_ledger.operation.duration", unit: "s",
            description: "Time from the request to the final status.",
            advice: new InstrumentAdvice<double>
            {
                // From an immediate approval to a payment that was only resolved by later checks.
                HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 900, 3600, 14400]
            });
        _webhookAttempts = meter.CreateCounter<long>(
            "payments_ledger.webhook.attempts",
            description: "Webhooks sent. Failed means that there are no attempts left.");
    }

    /// <summary>
    /// A counter that does not exist yet and then appears with the value 1 is not seen as an increase, so the first
    /// event after each start would be missing from the charts.
    /// </summary>
    public void StartAtZero()
    {
        foreach (var operation in new[] { Payment, Refund })
        {
            foreach (var status in new[] { Succeeded, Failed })
            {
                _finished.Add(0, new("operation", operation), new("status", status));
            }
        }

        foreach (var result in new[] { Delivered, Retrying, Failed })
        {
            _webhookAttempts.Add(0, new KeyValuePair<string, object?>("result", result));
        }
    }

    public void CountFinished(GatewayOperation operation, DateTimeOffset now)
    {
        KeyValuePair<string, object?> name = new("operation", operation is Refund ? Refund : Payment);
        KeyValuePair<string, object?> status = new(
            "status", operation.Status == PaymentStatus.Succeeded ? Succeeded : Failed);

        _finished.Add(1, name, status);
        _duration.Record(Math.Max(0, (now - operation.CreatedAt).TotalSeconds), name, status);
    }

    /// <param name="status">The status of the delivery after the attempt.</param>
    public void CountWebhookAttempt(DeliveryStatus status) => _webhookAttempts.Add(1, new KeyValuePair<string, object?>(
        "result", status switch
        {
            DeliveryStatus.Delivered => Delivered,
            DeliveryStatus.Failed => Failed,
            _ => Retrying
        }));
}
