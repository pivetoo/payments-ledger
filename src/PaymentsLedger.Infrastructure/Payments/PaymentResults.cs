using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Infrastructure.Payments;

/// <summary>
/// The only place that records what the gateway answered. The worker, the recovery sweep and the gateway's
/// notifications all come through here, in any order and possibly at the same time.
/// </summary>
public sealed class PaymentResults(
    PaymentsDbContext context, LedgerWriter ledger, TimeProvider timeProvider, ILogger<PaymentResults> logger)
{
    /// <summary>Records a result in its own transaction.</summary>
    public async Task RecordAsync(Guid paymentId, GatewayResult result, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await ApplyAsync(await LockAsync(paymentId, cancellationToken), result, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Everyone who changes a payment takes this lock first, so changes to one payment never overlap.
    /// Must be called inside a transaction.
    /// </summary>
    public async Task<Payment> LockAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        var payments = await context.Payments
            .FromSql($"SELECT * FROM payments WHERE id = {paymentId} FOR UPDATE")
            .ToListAsync(cancellationToken);

        return payments.SingleOrDefault() ?? throw new PaymentNotFoundException(paymentId);
    }

    /// <summary>Applies a result to a locked payment. The caller saves and commits.</summary>
    public async Task ApplyAsync(Payment payment, GatewayResult result, CancellationToken cancellationToken)
    {
        if (payment.Status is PaymentStatus.Succeeded or PaymentStatus.Failed)
        {
            if (Conflicts(payment, result))
            {
                logger.LogError(
                    "The gateway answered {Outcome} ({GatewayReference}) for payment {PaymentId}, "
                    + "which is already {Status} ({RecordedReference})",
                    result.Outcome, result.GatewayReference, payment.Id, payment.Status, payment.GatewayReference);
            }

            return;
        }

        var now = timeProvider.GetUtcNow();

        switch (result.Outcome)
        {
            case GatewayOutcome.Approved:
                payment.Succeed(result.GatewayReference!);
                await ledger.AddAsync(
                    [LedgerJournals.PaymentSucceeded(
                        payment.Id, payment.MerchantId, payment.Amount, payment.FeeAmount, payment.Currency, now)],
                    cancellationToken);
                context.OutboxMessages.Add(OutboxMessage.For(PaymentEvent.Succeeded(payment), now));
                break;

            case GatewayOutcome.Declined:
                payment.Fail(result.GatewayReference, result.FailureCode!);
                context.OutboxMessages.Add(OutboxMessage.For(PaymentEvent.Failed(payment), now));
                break;

            default:
                // Not a decline: the payment stays in processing until a later check gets a definite answer.
                logger.LogWarning("Payment {PaymentId} has no definite result yet", payment.Id);
                break;
        }
    }

    // Two different approvals for one payment would mean that the gateway charged twice.
    private static bool Conflicts(Payment payment, GatewayResult result) => result.Outcome switch
    {
        GatewayOutcome.Approved =>
            payment.Status != PaymentStatus.Succeeded || payment.GatewayReference != result.GatewayReference,
        GatewayOutcome.Declined => payment.Status != PaymentStatus.Failed,
        _ => false
    };
}

public sealed class PaymentNotFoundException(Guid paymentId) : Exception($"Payment {paymentId} does not exist.");
