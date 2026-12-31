using System.Text.RegularExpressions;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Domain.Payments;

public sealed partial class Payment : GatewayOperation
{
    /// <summary>999,999,999.99. Keeps every sum of payments far from the limits of a 64-bit integer.</summary>
    public const long MaxAmount = 99_999_999_999;

    public const int MaxReferenceLength = 255;

    private Payment()
    {
    }

    public Guid MerchantId { get; private set; }

    public long Amount { get; private set; }

    /// <summary>Fixed at creation, so a later change to the merchant's rate does not affect this payment.</summary>
    public long FeeAmount { get; private set; }

    public Currency Currency { get; private set; }

    /// <summary>The merchant's own identifier. It is free text and does not have to be unique.</summary>
    public string Reference { get; private set; } = null!;

    public string PaymentToken { get; private set; } = null!;

    /// <summary>The sum of the refunds that succeeded.</summary>
    public long RefundedAmount { get; private set; }

    /// <summary>The sum of the refunds without a final result.</summary>
    public long RefundReservedAmount { get; private set; }

    public long RefundableAmount => Amount - RefundedAmount - RefundReservedAmount;

    /// <summary>The gateway that handles this payment for its whole life.</summary>
    public string Provider { get; private set; } = null!;

    public static Payment Create(
        Merchant merchant, long amount, Currency currency, string reference, string paymentToken, string provider,
        DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amount, MaxAmount);

        if (!IsValidReference(reference))
        {
            throw new ArgumentException("The reference is not valid.", nameof(reference));
        }

        if (!IsValidToken(paymentToken))
        {
            throw new ArgumentException("Only test tokens are accepted.", nameof(paymentToken));
        }

        return new Payment
        {
            Id = Guid.CreateVersion7(now),
            MerchantId = merchant.Id,
            Amount = amount,
            FeeAmount = PlatformFee.Calculate(amount, merchant.FeeBps),
            Currency = currency,
            Reference = reference,
            PaymentToken = paymentToken,
            Provider = provider,
            CreatedAt = now
        };
    }

    internal void ReserveRefund(long amount)
    {
        if (Status != PaymentStatus.Succeeded)
        {
            throw new InvalidOperationException($"Payment {Id} is {Status} and cannot be refunded.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amount, RefundableAmount);
        RefundReservedAmount += amount;
    }

    internal void ConfirmRefund(long amount)
    {
        ReleaseRefund(amount);
        RefundedAmount += amount;
    }

    internal void ReleaseRefund(long amount)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amount, RefundReservedAmount);
        RefundReservedAmount -= amount;
    }

    public static bool IsValidReference(string? reference) =>
        !string.IsNullOrWhiteSpace(reference)
        && reference.Length <= MaxReferenceLength
        && !reference.Any(char.IsControl);

    /// <summary>Tokens have no digits, so a card number can never be accepted as one.</summary>
    public static bool IsValidToken(string? token) => token is not null && TestToken().IsMatch(token);

    [GeneratedRegex(@"\Atok_[a-z_]{1,60}\z")]
    private static partial Regex TestToken();
}
