using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Infrastructure.Payments;

public sealed class RefundResults(
    PaymentsDbContext context, LedgerWriter ledger, TimeProvider timeProvider, PaymentMetrics metrics,
    ILogger<RefundResults> logger)
    : OperationResults<Refund>(context, timeProvider, metrics, logger)
{
    public override async Task<Refund> LockAsync(Guid id, CancellationToken cancellationToken)
    {
        // The payment of a refund never changes, so it can be read before anything is locked.
        var paymentId = await Context.Refunds.Where(refund => refund.Id == id)
            .Select(refund => (Guid?)refund.PaymentId).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationNotFoundException(nameof(Refund), id);
        await Context.LockPaymentAsync(paymentId, cancellationToken);

        // Entity Framework connects the refund to the payment loaded above.
        var refunds = await Context.Refunds
            .FromSql($"SELECT * FROM refunds WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken);

        return refunds.Single();
    }

    public override GatewayRequest ToRequest(Refund operation) => GatewayRefund.For(operation);

    protected override Task PostAsync(Refund operation, DateTimeOffset now, CancellationToken cancellationToken) =>
        ledger.AddAsync(
            [LedgerJournals.RefundSucceeded(
                operation.Id, operation.Payment.MerchantId, operation.Amount, operation.Payment.Currency, now)],
            cancellationToken);

    protected override PaymentEvent SucceededEvent(Refund operation) => PaymentEvent.Succeeded(operation);

    protected override PaymentEvent FailedEvent(Refund operation) => PaymentEvent.Failed(operation);
}
