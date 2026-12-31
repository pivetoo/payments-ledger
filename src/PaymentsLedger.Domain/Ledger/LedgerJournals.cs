namespace PaymentsLedger.Domain.Ledger;

/// <summary>Builds the journal for each business event.</summary>
public static class LedgerJournals
{
    public static Journal PaymentSucceeded(
        Guid paymentId, Guid merchantId, long amount, long platformFee, Currency currency, DateTimeOffset occurredAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfNegative(platformFee);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(platformFee, amount);

        return Create(JournalEventType.PaymentSucceeded, paymentId, occurredAt,
            (AccountKey.Platform(AccountCode.GatewayReceivable, currency), amount),
            (AccountKey.ForMerchant(merchantId, currency), -(amount - platformFee)),
            (AccountKey.Platform(AccountCode.PlatformFeeRevenue, currency), -platformFee));
    }

    /// <remarks>A gateway fee larger than the amount is valid and takes money out of <c>cash</c>.</remarks>
    public static Journal PaymentSettled(
        Guid paymentId, long amount, long gatewayFee, Currency currency, DateTimeOffset occurredAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfNegative(gatewayFee);

        return Create(JournalEventType.PaymentSettled, paymentId, occurredAt,
            (AccountKey.Platform(AccountCode.Cash, currency), amount - gatewayFee),
            (AccountKey.Platform(AccountCode.GatewayFeeExpense, currency), gatewayFee),
            (AccountKey.Platform(AccountCode.GatewayReceivable, currency), -amount));
    }

    /// <remarks>The platform fee is not returned, so the merchant's balance may become negative.</remarks>
    public static Journal RefundSucceeded(
        Guid refundId, Guid merchantId, long amount, Currency currency, DateTimeOffset occurredAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        return Create(JournalEventType.RefundSucceeded, refundId, occurredAt,
            (AccountKey.ForMerchant(merchantId, currency), amount),
            (AccountKey.Platform(AccountCode.GatewayReceivable, currency), -amount));
    }

    public static Journal RefundSettled(
        Guid refundId, long amount, long gatewayFee, Currency currency, DateTimeOffset occurredAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfNegative(gatewayFee);

        return Create(JournalEventType.RefundSettled, refundId, occurredAt,
            (AccountKey.Platform(AccountCode.GatewayReceivable, currency), amount),
            (AccountKey.Platform(AccountCode.GatewayFeeExpense, currency), gatewayFee),
            (AccountKey.Platform(AccountCode.Cash, currency), -checked(amount + gatewayFee)));
    }

    // Positive amounts are debits, negative amounts are credits, and zeros are omitted.
    private static Journal Create(
        JournalEventType eventType, Guid sourceId, DateTimeOffset occurredAt,
        params (AccountKey Account, long SignedAmount)[] lines) =>
        new(eventType, sourceId, occurredAt, lines
            .Where(line => line.SignedAmount != 0)
            .Select(line => new Posting(
                line.Account,
                line.SignedAmount > 0 ? EntryDirection.Debit : EntryDirection.Credit,
                Math.Abs(line.SignedAmount))));
}
