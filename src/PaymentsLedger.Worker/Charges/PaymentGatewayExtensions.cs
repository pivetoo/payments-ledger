using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Worker.Charges;

internal static class PaymentGatewayExtensions
{
    /// <summary>
    /// Finishes a charge that an earlier attempt may have submitted. It asks first, and submits only if the
    /// gateway does not know the charge. The reference is the same, so even a request that is still on its way
    /// cannot cause a second charge.
    /// </summary>
    public static async Task<GatewayResult> ResumeChargeAsync(
        this IPaymentGateway gateway, GatewayCharge charge, CancellationToken cancellationToken)
    {
        var existing = await gateway.FindChargeAsync(charge.Reference, cancellationToken);

        return existing.Outcome == GatewayOutcome.NotFound
            ? await gateway.ChargeAsync(charge, cancellationToken)
            : existing;
    }
}
