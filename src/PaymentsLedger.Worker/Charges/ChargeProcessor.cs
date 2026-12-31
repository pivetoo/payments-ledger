using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Worker.Charges;

/// <summary>Charges a payment exactly once, even when its message is delivered many times.</summary>
public sealed class ChargeProcessor(
    PaymentsDbContext context, PaymentResults results, IPaymentGateway gateway, TimeProvider timeProvider,
    WorkerOptions options)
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
        var result = start.MayAlreadyBeCharged
            ? await gateway.ResumeChargeAsync(start.Charge, cancellationToken)
            : await gateway.ChargeAsync(start.Charge, cancellationToken);

        await FinishAsync(messageId, paymentId, result, cancellationToken);
    }

    private sealed record Start(GatewayCharge Charge, bool MayAlreadyBeCharged);

    /// <returns>What to charge, or null when there is nothing left to do.</returns>
    private async Task<Start?> StartAsync(Guid messageId, Guid paymentId, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var payment = await results.LockAsync(paymentId, cancellationToken);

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
            ? new Start(GatewayCharge.For(payment), mayAlreadyBeCharged)
            : null;
    }

    private async Task FinishAsync(
        Guid messageId, Guid paymentId, GatewayResult result, CancellationToken cancellationToken)
    {
        // Forget what the first transaction read: the payment may have changed during the gateway call.
        context.ChangeTracker.Clear();

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var payment = await results.LockAsync(paymentId, cancellationToken);

        // Recorded even if another delivery of this message finished first: that one may have had no definite
        // answer. The row lock and the payment status prevent recording a result twice.
        await results.ApplyAsync(payment, result, cancellationToken);

        if (!await IsProcessedAsync(messageId, cancellationToken))
        {
            MarkProcessed(messageId);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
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
