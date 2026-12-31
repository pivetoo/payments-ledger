using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Domain.Payments;

/// <summary>
/// A payment gateway. The reference is always our own identifier, and the gateway must treat it as an
/// idempotency key: two submissions with one reference can never produce two charges or two refunds.
/// </summary>
public interface IPaymentGateway
{
    Task<GatewayResult> ChargeAsync(GatewayCharge charge, CancellationToken cancellationToken);

    Task<GatewayResult> RefundAsync(GatewayRefund refund, CancellationToken cancellationToken);

    /// <summary>Finds a charge or a refund by our reference.</summary>
    Task<GatewayResult> FindAsync(Guid reference, CancellationToken cancellationToken);

    /// <summary>Checks who sent a notification and reads it.</summary>
    GatewayWebhook ReadWebhook(string? signature, ReadOnlySpan<byte> body);
}

/// <param name="IsAuthentic">False when the signature is missing, wrong or too old.</param>
/// <param name="Result">Approved or declined, or null when the body cannot be read.</param>
public sealed record GatewayWebhook(bool IsAuthentic, Guid Reference = default, GatewayResult? Result = null);

/// <param name="Reference">Our identifier for the payment or refund.</param>
public abstract record GatewayRequest(Guid Reference);

public sealed record GatewayCharge(Guid Reference, long Amount, Currency Currency, string PaymentToken)
    : GatewayRequest(Reference)
{
    public static GatewayCharge For(Payment payment) =>
        new(payment.Id, payment.Amount, payment.Currency, payment.PaymentToken);
}

/// <param name="ChargeReference">The gateway's identifier for the charge being refunded.</param>
public sealed record GatewayRefund(Guid Reference, string ChargeReference, long Amount, Currency Currency)
    : GatewayRequest(Reference)
{
    public static GatewayRefund For(Refund refund) =>
        new(refund.Id, refund.Payment.GatewayReference!, refund.Amount, refund.Payment.Currency);
}

public enum GatewayOutcome
{
    /// <summary>There is no definite answer. The operation may or may not have happened.</summary>
    Unknown,
    Approved,
    Declined,

    /// <summary>The gateway does not know the reference, and submitting again with the same reference is safe.</summary>
    NotFound
}

public sealed record GatewayResult
{
    public static readonly GatewayResult Unknown = new() { Outcome = GatewayOutcome.Unknown };

    public static readonly GatewayResult NotFound = new() { Outcome = GatewayOutcome.NotFound };

    private GatewayResult()
    {
    }

    public required GatewayOutcome Outcome { get; init; }

    public string? GatewayReference { get; private init; }

    public string? FailureCode { get; private init; }

    public static GatewayResult Approved(string gatewayReference) =>
        new() { Outcome = GatewayOutcome.Approved, GatewayReference = gatewayReference };

    public static GatewayResult Declined(string? gatewayReference, string failureCode) =>
        new() { Outcome = GatewayOutcome.Declined, GatewayReference = gatewayReference, FailureCode = failureCode };
}
