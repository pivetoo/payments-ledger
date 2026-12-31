using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Worker.Charges;

/// <summary>Charges a payment exactly once, even when its message is delivered many times.</summary>
public sealed class ChargeProcessor(
    PaymentsDbContext context, LedgerWriter ledger, IPaymentGateway gateway, TimeProvider timeProvider,
    WorkerOptions options, ILogger<ChargeProcessor> logger)
{
    private const string Consumer = "charge";

    public async Task ProcessAsync(Guid messageId, Guid paymentId, CancellationToken cancellationToken)
    {
        var start = await StartAsync(messageId, paymentId, cancellationToken);

        if (start is null)
        {
            return;
        }

        // No transaction is open here, so a slow gateway does not hold database locks.
        var result = await AskGatewayAsync(start, cancellationToken);

        await FinishAsync(messageId, paymentId, result, cancellationToken);
    }

    private sealed record Start(GatewayCharge Charge, bool MayAlreadyBeCharged);

    /// <returns>What to charge, or null when there is nothing left to do.</returns>
    private async Task<Start?> StartAsync(Guid messageId, Guid paymentId, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var payment = await LockPaymentAsync(paymentId, cancellationToken);

        if (await IsProcessedAsync(messageId, cancellationToken))
        {
            return null;
        }

        // A payment found in processing means an earlier attempt stopped at an unknown point.
        var mayAlreadyBeCharged = payment.Status == PaymentStatus.Processing;

        if (payment.Status == PaymentStatus.Pending)
        {
            payment.StartProcessing(timeProvider.GetUtcNow() + options.FirstCheckDelay);
        }
        else if (!mayAlreadyBeCharged)
        {
            MarkProcessed(messageId);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return payment.Status == PaymentStatus.Processing
            ? new Start(
                new GatewayCharge(payment.Id, payment.Amount, payment.Currency, payment.PaymentToken),
                mayAlreadyBeCharged)
            : null;
    }

    private async Task<GatewayResult> AskGatewayAsync(Start start, CancellationToken cancellationToken)
    {
        if (start.MayAlreadyBeCharged)
        {
            var existing = await gateway.FindChargeAsync(start.Charge.Reference, cancellationToken);

            if (existing.Outcome != GatewayOutcome.NotFound)
            {
                return existing;
            }
        }

        return await gateway.ChargeAsync(start.Charge, cancellationToken);
    }

    private async Task FinishAsync(
        Guid messageId, Guid paymentId, GatewayResult result, CancellationToken cancellationToken)
    {
        // Forget what the first transaction read: the payment may have changed during the gateway call.
        context.ChangeTracker.Clear();

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var payment = await LockPaymentAsync(paymentId, cancellationToken);

        // Recorded even if another delivery of this message finished first: that one may have had no definite
        // answer. The row lock and the payment status prevent recording a result twice.
        await RecordAsync(payment, result, cancellationToken);

        if (!await IsProcessedAsync(messageId, cancellationToken))
        {
            MarkProcessed(messageId);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RecordAsync(Payment payment, GatewayResult result, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        if (payment.Status is PaymentStatus.Succeeded or PaymentStatus.Failed)
        {
            var conflicts = payment.Status == PaymentStatus.Succeeded
                ? result.Outcome == GatewayOutcome.Declined
                : result.Outcome == GatewayOutcome.Approved;

            if (conflicts)
            {
                logger.LogError(
                    "The gateway answered {Outcome} for payment {PaymentId}, which is already {Status}",
                    result.Outcome, payment.Id, payment.Status);
            }

            return;
        }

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

    // Everyone who changes a payment takes this lock first, so changes to one payment never overlap.
    private async Task<Payment> LockPaymentAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        var payments = await context.Payments
            .FromSql($"SELECT * FROM payments WHERE id = {paymentId} FOR UPDATE")
            .ToListAsync(cancellationToken);

        return payments.SingleOrDefault() ?? throw new PaymentNotFoundException(paymentId);
    }

    private Task<bool> IsProcessedAsync(Guid messageId, CancellationToken cancellationToken) =>
        context.InboxMessages.AnyAsync(
            message => message.Consumer == Consumer && message.MessageId == messageId, cancellationToken);

    private void MarkProcessed(Guid messageId) => context.InboxMessages.Add(new InboxMessage
    {
        Consumer = Consumer,
        MessageId = messageId,
        ProcessedAt = timeProvider.GetUtcNow()
    });
}

/// <summary>Payments are stored before their event, so this message can never become valid.</summary>
public sealed class PaymentNotFoundException(Guid paymentId) : Exception($"Payment {paymentId} does not exist.");
