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

    /// <summary>The gateway that handles this payment for its whole life.</summary>
    public string Provider { get; private set; } = null!;

    /// <summary>The identifier assigned by the gateway. The reference sent to it is <see cref="Id"/>.</summary>
    public string? GatewayReference { get; private set; }

    public string? FailureCode { get; private set; }

    /// <summary>When to ask the gateway again, while the result is not known.</summary>
    public DateTimeOffset? NextCheckAt { get; private set; }

    /// <summary>How many checks have been scheduled after the first one.</summary>
    public int GatewayChecks { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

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
            Status = PaymentStatus.Pending,
            Provider = provider,
            CreatedAt = now
        };
    }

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
            throw new InvalidOperationException($"Payment {Id} is {Status} and needs no check.");
        }

        GatewayChecks++;
        // The exponent is limited because the number of checks is not.
        var delay = firstDelay * Math.Pow(2, Math.Min(GatewayChecks, 20));
        NextCheckAt = now + (delay < maxDelay ? delay : maxDelay);
    }

    public void Succeed(string gatewayReference)
    {
        MoveTo(PaymentStatus.Succeeded, from: PaymentStatus.Processing);
        GatewayReference = gatewayReference;
        NextCheckAt = null;
    }

    public void Fail(string? gatewayReference, string failureCode)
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
            throw new InvalidPaymentTransitionException(Id, Status, next);
        }

        Status = next;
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

public sealed class InvalidPaymentTransitionException(Guid paymentId, PaymentStatus current, PaymentStatus next)
    : Exception($"Payment {paymentId} cannot move from {current} to {next}.");
