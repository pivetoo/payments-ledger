using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Infrastructure.Payments;

public sealed class PaymentResults(
    PaymentsDbContext context, LedgerWriter ledger, TimeProvider timeProvider, PaymentMetrics metrics,
    ILogger<PaymentResults> logger)
    : OperationResults<Payment>(context, timeProvider, metrics, logger)
{
    public override async Task<Payment> LockAsync(Guid id, CancellationToken cancellationToken) =>
        await Context.LockPaymentAsync(id, cancellationToken)
        ?? throw new OperationNotFoundException(nameof(Payment), id);

    public override GatewayRequest ToRequest(Payment operation) => GatewayCharge.For(operation);

    protected override Task PostAsync(Payment operation, DateTimeOffset now, CancellationToken cancellationToken) =>
        ledger.AddAsync(
            [LedgerJournals.PaymentSucceeded(
                operation.Id, operation.MerchantId, operation.Amount, operation.FeeAmount, operation.Currency, now)],
            cancellationToken);

    protected override PaymentEvent SucceededEvent(Payment operation) => PaymentEvent.Succeeded(operation);

    protected override PaymentEvent FailedEvent(Payment operation) => PaymentEvent.Failed(operation);
}

public static class PaymentLocking
{
    /// <summary>Reads a payment and keeps others from changing it, or its refunds, until the transaction ends.</summary>
    public static async Task<Payment?> LockPaymentAsync(
        this PaymentsDbContext context, Guid id, CancellationToken cancellationToken)
    {
        var payments = await context.Payments
            .FromSql($"SELECT * FROM payments WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken);

        return payments.SingleOrDefault();
    }
}
