namespace PaymentsLedger.Domain.Payments;

/// <summary>
/// Returns all or part of a payment. Its amount is reserved on the payment while the result is not known, so
/// that several refunds together can never exceed the amount paid.
/// </summary>
public sealed class Refund : GatewayOperation
{
    private Refund()
    {
    }

    public Guid PaymentId { get; private set; }

    public Payment Payment { get; private set; } = null!;

    public long Amount { get; private set; }

    /// <remarks>The payment's row must be locked, or another refund could reserve the same amount.</remarks>
    public static Refund Create(Payment payment, long amount, DateTimeOffset now)
    {
        payment.ReserveRefund(amount);

        return new Refund
        {
            Id = Guid.CreateVersion7(now),
            PaymentId = payment.Id,
            Payment = payment,
            Amount = amount,
            CreatedAt = now
        };
    }

    public override void Succeed(string gatewayReference)
    {
        base.Succeed(gatewayReference);
        Payment.ConfirmRefund(Amount);
    }

    public override void Fail(string? gatewayReference, string failureCode)
    {
        base.Fail(gatewayReference, failureCode);
        Payment.ReleaseRefund(Amount);
    }
}
