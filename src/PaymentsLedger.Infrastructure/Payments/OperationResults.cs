using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Infrastructure.Payments;

/// <summary>
/// The only place that records what the gateway answered. The worker, the recovery sweep and the gateway's
/// notifications all come through here, in any order and possibly at the same time.
/// </summary>
public abstract class OperationResults<TOperation>(
    PaymentsDbContext context, TimeProvider timeProvider, PaymentMetrics metrics, ILogger logger)
    where TOperation : GatewayOperation
{
    protected PaymentsDbContext Context { get; } = context;

    /// <summary>
    /// Everyone who changes a payment or its refunds takes the payment's lock first, so changes never overlap
    /// and two transactions cannot wait for each other. Must be called inside a transaction.
    /// </summary>
    public abstract Task<TOperation> LockAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Describes a locked operation to the gateway.</summary>
    public abstract GatewayRequest ToRequest(TOperation operation);

    /// <summary>Records a result in its own transaction.</summary>
    public async Task RecordAsync(Guid id, GatewayResult result, CancellationToken cancellationToken)
    {
        await using var transaction = await Context.Database.BeginTransactionAsync(cancellationToken);
        var operation = await LockAsync(id, cancellationToken);
        var finished = await ApplyAsync(operation, result, cancellationToken);
        await Context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (finished)
        {
            CountFinished(operation);
        }
    }

    /// <summary>Call this after the commit, so that a result that was not stored is not counted.</summary>
    public void CountFinished(TOperation operation) => metrics.CountFinished(operation, timeProvider.GetUtcNow());

    /// <summary>Applies a result to a locked operation. The caller saves and commits.</summary>
    /// <returns>True if the operation now has its final status.</returns>
    public async Task<bool> ApplyAsync(TOperation operation, GatewayResult result, CancellationToken cancellationToken)
    {
        if (operation.Status is PaymentStatus.Succeeded or PaymentStatus.Failed)
        {
            if (Conflicts(operation, result))
            {
                logger.LogError(
                    "The gateway answered {Outcome} ({GatewayReference}) for {Operation} {Id}, "
                    + "which is already {Status} ({RecordedReference})",
                    result.Outcome, result.GatewayReference, typeof(TOperation).Name, operation.Id,
                    operation.Status, operation.GatewayReference);
            }

            return false;
        }

        var now = timeProvider.GetUtcNow();

        switch (result.Outcome)
        {
            case GatewayOutcome.Approved:
                operation.Succeed(result.GatewayReference!);
                await PostAsync(operation, now, cancellationToken);
                Context.OutboxMessages.Add(OutboxMessage.For(SucceededEvent(operation), now));
                return true;

            case GatewayOutcome.Declined:
                operation.Fail(result.GatewayReference, result.FailureCode!);
                Context.OutboxMessages.Add(OutboxMessage.For(FailedEvent(operation), now));
                return true;

            default:
                // Not a decline: the operation stays in processing until a later check gets a definite answer.
                logger.LogWarning("{Operation} {Id} has no definite result yet", typeof(TOperation).Name, operation.Id);
                return false;
        }
    }

    /// <summary>Posts the journal of an operation that succeeded.</summary>
    protected abstract Task PostAsync(TOperation operation, DateTimeOffset now, CancellationToken cancellationToken);

    protected abstract PaymentEvent SucceededEvent(TOperation operation);

    protected abstract PaymentEvent FailedEvent(TOperation operation);

    // Two different approvals for one reference would mean that the gateway moved the money twice.
    private static bool Conflicts(TOperation operation, GatewayResult result) => result.Outcome switch
    {
        GatewayOutcome.Approved =>
            operation.Status != PaymentStatus.Succeeded || operation.GatewayReference != result.GatewayReference,
        GatewayOutcome.Declined => operation.Status != PaymentStatus.Failed,
        _ => false
    };
}

public sealed class OperationNotFoundException(string name, Guid id) : Exception($"{name} {id} does not exist.");
