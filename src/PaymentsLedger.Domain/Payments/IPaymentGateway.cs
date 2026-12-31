using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Domain.Payments;

/// <summary>
/// A payment gateway. The reference is always our own identifier, and the gateway must treat it as an
/// idempotency key: two submissions with one reference can never produce two charges.
/// </summary>
public interface IPaymentGateway
{
    Task<GatewayResult> ChargeAsync(GatewayCharge charge, CancellationToken cancellationToken);

    Task<GatewayResult> FindChargeAsync(Guid reference, CancellationToken cancellationToken);
}

public sealed record GatewayCharge(Guid Reference, long Amount, Currency Currency, string PaymentToken);

public enum GatewayOutcome
{
    /// <summary>There is no definite answer. The charge may or may not exist.</summary>
    Unknown,
    Approved,
    Declined,

    /// <summary>The gateway has no such charge, and submitting again with the same reference is safe.</summary>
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
