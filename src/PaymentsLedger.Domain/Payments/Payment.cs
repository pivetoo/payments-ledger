using System.Text.RegularExpressions;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Domain.Payments;

public enum PaymentStatus
{
    Pending = 1,
    Processing,
    Succeeded,
    Failed
}

public sealed partial class Payment
{
    /// <summary>999,999,999.99. Keeps every sum of payments far from the limits of a 64-bit integer.</summary>
    public const long MaxAmount = 99_999_999_999;

    public const int MaxReferenceLength = 255;

    private Payment()
    {
    }

    public Guid Id { get; private set; }

    public Guid MerchantId { get; private set; }

    public long Amount { get; private set; }

    /// <summary>Fixed at creation, so a later change to the merchant's rate does not affect this payment.</summary>
    public long FeeAmount { get; private set; }

    public Currency Currency { get; private set; }

    /// <summary>The merchant's own identifier. It is free text and does not have to be unique.</summary>
    public string Reference { get; private set; } = null!;

    public string PaymentToken { get; private set; } = null!;

    public PaymentStatus Status { get; private set; }

    public long RefundedAmount { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static Payment Create(
        Merchant merchant, long amount, Currency currency, string reference, string paymentToken, DateTimeOffset now)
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
            Status = PaymentStatus.Pending,
            CreatedAt = now
        };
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
