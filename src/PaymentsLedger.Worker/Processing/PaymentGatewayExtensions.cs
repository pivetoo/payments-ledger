using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Worker.Processing;

internal static class PaymentGatewayExtensions
{
    public static Task<GatewayResult> SubmitAsync(
        this IPaymentGateway gateway, GatewayRequest request, CancellationToken cancellationToken) => request switch
        {
            GatewayCharge charge => gateway.ChargeAsync(charge, cancellationToken),
            GatewayRefund refund => gateway.RefundAsync(refund, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };

    /// <summary>
    /// Finishes a request that an earlier attempt may have submitted. It asks first, and submits only if the
    /// gateway does not know the reference. The reference is the same, so even a request that is still on its
    /// way cannot move the money twice.
    /// </summary>
    public static async Task<GatewayResult> ResumeAsync(
        this IPaymentGateway gateway, GatewayRequest request, CancellationToken cancellationToken)
    {
        var existing = await gateway.FindAsync(request.Reference, cancellationToken);

        return existing.Outcome == GatewayOutcome.NotFound
            ? await gateway.SubmitAsync(request, cancellationToken)
            : existing;
    }
}
