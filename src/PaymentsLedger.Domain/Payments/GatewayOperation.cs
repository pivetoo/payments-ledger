namespace PaymentsLedger.Domain.Payments;

/// <summary>A refund goes through the same statuses as a payment.</summary>
public enum PaymentStatus
{
    Pending = 1,
    Processing,
    Succeeded,
    Failed
}

/// <summary>Something the gateway does for us, a charge or a refund. The status only moves forward.</summary>
public abstract class GatewayOperation
{
    /// <summary>Also the reference sent to the gateway, which treats it as an idempotency key.</summary>
    public Guid Id { get; protected set; }

    public PaymentStatus Status { get; private set; } = PaymentStatus.Pending;

    /// <summary>The identifier assigned by the gateway.</summary>
    public string? GatewayReference { get; private set; }

    public string? FailureCode { get; private set; }

    /// <summary>When to ask the gateway again, while the result is not known.</summary>
    public DateTimeOffset? NextCheckAt { get; private set; }

    /// <summary>How many checks have been scheduled after the first one.</summary>
    public int GatewayChecks { get; private set; }

    public DateTimeOffset CreatedAt { get; protected set; }

    public void StartProcessing(DateTimeOffset nextCheckAt)
    {
        MoveTo(PaymentStatus.Processing, from: PaymentStatus.Pending);
        NextCheckAt = nextCheckAt;
    }

    /// <summary>Waits twice as long as the last time, up to a maximum.</summary>
    public void ScheduleNextCheck(DateTimeOffset now, TimeSpan firstDelay, TimeSpan maxDelay)
    {
        if (Status != PaymentStatus.Processing)
        {
            throw new InvalidOperationException($"{GetType().Name} {Id} is {Status} and needs no check.");
        }

        GatewayChecks++;
        // The exponent is limited because the number of checks is not.
        var delay = firstDelay * Math.Pow(2, Math.Min(GatewayChecks, 20));
        NextCheckAt = now + (delay < maxDelay ? delay : maxDelay);
    }

    public virtual void Succeed(string gatewayReference)
    {
        MoveTo(PaymentStatus.Succeeded, from: PaymentStatus.Processing);
        GatewayReference = gatewayReference;
        NextCheckAt = null;
    }

    public virtual void Fail(string? gatewayReference, string failureCode)
    {
        MoveTo(PaymentStatus.Failed, from: PaymentStatus.Processing);
        GatewayReference = gatewayReference;
        FailureCode = failureCode;
        NextCheckAt = null;
    }

    private void MoveTo(PaymentStatus next, PaymentStatus from)
    {
        if (Status != from)
        {
            throw new InvalidStatusTransitionException(this, next);
        }

        Status = next;
    }
}

public sealed class InvalidStatusTransitionException(GatewayOperation operation, PaymentStatus next)
    : Exception($"{operation.GetType().Name} {operation.Id} cannot move from {operation.Status} to {next}.");
