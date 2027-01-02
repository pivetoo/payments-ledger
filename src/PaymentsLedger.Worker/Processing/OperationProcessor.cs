using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Worker.Processing;

/// <summary>Submits a charge or a refund exactly once, even when its message is delivered many times.</summary>
/// <param name="consumer">Identifies this consumer in the inbox.</param>
public abstract class OperationProcessor<TOperation>(
    string consumer, PaymentsDbContext context, OperationResults<TOperation> results, IPaymentGateway gateway,
    TimeProvider timeProvider, WorkerOptions options) : IOperationProcessor
    where TOperation : GatewayOperation
{
    public async Task ProcessAsync(Guid messageId, Guid operationId, CancellationToken cancellationToken)
    {
        var start = await StartAsync(messageId, operationId, cancellationToken);

        if (start is null)
        {
            return;
        }

        // No transaction is open here, so a slow gateway does not hold database locks.
        var result = start.MayBeSubmitted
            ? await gateway.ResumeAsync(start.Request, cancellationToken)
            : await gateway.SubmitAsync(start.Request, cancellationToken);

        await FinishAsync(messageId, operationId, result, cancellationToken);
    }

    private sealed record Start(GatewayRequest Request, bool MayBeSubmitted);

    /// <returns>What to submit, or null when there is nothing left to do.</returns>
    private async Task<Start?> StartAsync(Guid messageId, Guid operationId, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var operation = await results.LockAsync(operationId, cancellationToken);

        if (await IsProcessedAsync(messageId, cancellationToken))
        {
            return null;
        }

        // An operation found in processing means an earlier attempt stopped at an unknown point.
        var mayBeSubmitted = operation.Status == PaymentStatus.Processing;

        if (operation.Status == PaymentStatus.Pending)
        {
            operation.StartProcessing(timeProvider.GetUtcNow() + options.FirstCheckDelay);
        }
        else if (!mayBeSubmitted)
        {
            MarkProcessed(messageId);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return operation.Status == PaymentStatus.Processing
            ? new Start(results.ToRequest(operation), mayBeSubmitted)
            : null;
    }

    private async Task FinishAsync(
        Guid messageId, Guid operationId, GatewayResult result, CancellationToken cancellationToken)
    {
        // Forget what the first transaction read: the operation may have changed during the gateway call.
        context.ChangeTracker.Clear();

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var operation = await results.LockAsync(operationId, cancellationToken);

        // Recorded even if another delivery of this message finished first: that one may have had no definite
        // answer. The row lock and the status prevent recording a result twice.
        var finished = await results.ApplyAsync(operation, result, cancellationToken);

        if (!await IsProcessedAsync(messageId, cancellationToken))
        {
            MarkProcessed(messageId);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (finished)
        {
            results.CountFinished(operation);
        }
    }

    private Task<bool> IsProcessedAsync(Guid messageId, CancellationToken cancellationToken) =>
        context.InboxMessages.AnyAsync(
            message => message.Consumer == consumer && message.MessageId == messageId, cancellationToken);

    private void MarkProcessed(Guid messageId) => context.InboxMessages.Add(new InboxMessage
    {
        Consumer = consumer,
        MessageId = messageId,
        ProcessedAt = timeProvider.GetUtcNow()
    });
}
