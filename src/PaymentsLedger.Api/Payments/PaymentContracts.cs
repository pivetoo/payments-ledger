using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Api.Payments;

/// <remarks>Every field is nullable so that a missing one becomes a validation error for that field.</remarks>
public sealed record CreatePaymentRequest(long? Amount, string? Currency, string? PaymentToken, string? Reference)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();

        if (Amount is not (> 0 and <= Payment.MaxAmount))
        {
            errors["amount"] = [$"Must be an integer in minor units, from 1 to {Payment.MaxAmount}."];
        }

        if (!EnumText<Currency>.TryFromText(Currency, out _))
        {
            errors["currency"] = ["Must be BRL or USD."];
        }

        if (!Payment.IsValidToken(PaymentToken))
        {
            errors["payment_token"] = ["Must be a test token, such as tok_success."];
        }

        if (!Payment.IsValidReference(Reference))
        {
            errors["reference"] =
                [$"Is required, with up to {Payment.MaxReferenceLength} characters and no control characters."];
        }

        return errors;
    }
}

public sealed record PaymentResponse(
    Guid Id, string Status, long Amount, long RefundedAmount, string Currency, string Reference)
{
    public static PaymentResponse From(Payment payment) => new(
        payment.Id,
        EnumText<PaymentStatus>.ToText(payment.Status),
        payment.Amount,
        payment.RefundedAmount,
        EnumText<Currency>.ToText(payment.Currency),
        payment.Reference);
}

public sealed record PaymentListResponse(IReadOnlyList<PaymentResponse> Data, Guid? NextCursor);
