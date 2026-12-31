using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.UnitTests.Ledger;

public class LedgerJournalsTests
{
    private static readonly Guid Source = Guid.CreateVersion7();
    private static readonly Guid Merchant = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly AccountKey Receivable = AccountKey.Platform(AccountCode.GatewayReceivable, Currency.BRL);
    private static readonly AccountKey Cash = AccountKey.Platform(AccountCode.Cash, Currency.BRL);
    private static readonly AccountKey FeeRevenue = AccountKey.Platform(AccountCode.PlatformFeeRevenue, Currency.BRL);
    private static readonly AccountKey GatewayFee = AccountKey.Platform(AccountCode.GatewayFeeExpense, Currency.BRL);
    private static readonly AccountKey Payable = AccountKey.ForMerchant(Merchant, Currency.BRL);

    [Fact]
    public void Payment_succeeded_splits_the_amount_between_merchant_and_platform() =>
        AssertPostings(
            LedgerJournals.PaymentSucceeded(Source, Merchant, 10_000, 400, Currency.BRL, Now),
            JournalEventType.PaymentSucceeded,
            Debit(Receivable, 10_000), Credit(Payable, 9_600), Credit(FeeRevenue, 400));

    [Fact]
    public void Payment_succeeded_omits_a_zero_fee() =>
        AssertPostings(
            LedgerJournals.PaymentSucceeded(Source, Merchant, 1, 0, Currency.BRL, Now),
            JournalEventType.PaymentSucceeded,
            Debit(Receivable, 1), Credit(Payable, 1));

    [Fact]
    public void Payment_succeeded_omits_the_merchant_when_the_fee_takes_everything() =>
        AssertPostings(
            LedgerJournals.PaymentSucceeded(Source, Merchant, 1, 1, Currency.BRL, Now),
            JournalEventType.PaymentSucceeded,
            Debit(Receivable, 1), Credit(FeeRevenue, 1));

    [Fact]
    public void Payment_settled_records_cash_net_of_the_gateway_fee() =>
        AssertPostings(
            LedgerJournals.PaymentSettled(Source, 10_000, 250, Currency.BRL, Now),
            JournalEventType.PaymentSettled,
            Debit(Cash, 9_750), Debit(GatewayFee, 250), Credit(Receivable, 10_000));

    [Fact]
    public void Payment_settled_credits_cash_when_the_gateway_fee_exceeds_the_amount() =>
        AssertPostings(
            LedgerJournals.PaymentSettled(Source, 10, 30, Currency.BRL, Now),
            JournalEventType.PaymentSettled,
            Credit(Cash, 20), Debit(GatewayFee, 30), Credit(Receivable, 10));

    [Fact]
    public void Refund_succeeded_does_not_return_the_platform_fee() =>
        AssertPostings(
            LedgerJournals.RefundSucceeded(Source, Merchant, 3_000, Currency.BRL, Now),
            JournalEventType.RefundSucceeded,
            Debit(Payable, 3_000), Credit(Receivable, 3_000));

    [Fact]
    public void Refund_settled_includes_the_gateway_fee() =>
        AssertPostings(
            LedgerJournals.RefundSettled(Source, 3_000, 50, Currency.BRL, Now),
            JournalEventType.RefundSettled,
            Debit(Receivable, 3_000), Debit(GatewayFee, 50), Credit(Cash, 3_050));

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void Payment_succeeded_rejects_a_fee_outside_the_amount(long fee) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            LedgerJournals.PaymentSucceeded(Source, Merchant, 100, fee, Currency.BRL, Now));

    [Fact]
    public void Books_stay_balanced_and_receivable_clears_after_thousands_of_random_operations()
    {
        var random = new Random(20261230);
        var postings = new List<Posting>();

        for (var i = 0; i < 5_000; i++)
        {
            var amount = random.NextInt64(1, 1_000_000);
            var refund = random.NextInt64(1, amount + 1);
            var fee = PlatformFee.Calculate(amount, random.Next(0, 10_001));

            postings.AddRange(LedgerJournals.PaymentSucceeded(Source, Merchant, amount, fee, Currency.BRL, Now).Postings);
            postings.AddRange(LedgerJournals.RefundSucceeded(Source, Merchant, refund, Currency.BRL, Now).Postings);
            postings.AddRange(LedgerJournals.PaymentSettled(Source, amount, random.Next(0, 500), Currency.BRL, Now).Postings);
            postings.AddRange(LedgerJournals.RefundSettled(Source, refund, random.Next(0, 500), Currency.BRL, Now).Postings);
        }

        Assert.Equal(0, postings.Sum(Signed));
        Assert.Equal(0, postings.Where(posting => posting.Account == Receivable).Sum(Signed));
    }

    private static long Signed(Posting posting) =>
        posting.Direction == EntryDirection.Debit ? posting.Amount : -posting.Amount;

    private static Posting Debit(AccountKey account, long amount) => new(account, EntryDirection.Debit, amount);

    private static Posting Credit(AccountKey account, long amount) => new(account, EntryDirection.Credit, amount);

    private static void AssertPostings(Journal journal, JournalEventType eventType, params Posting[] expected)
    {
        Assert.Equal(eventType, journal.EventType);
        Assert.Equal(Source, journal.SourceId);
        Assert.Equal(Now, journal.OccurredAt);
        Assert.Equivalent(expected, journal.Postings, strict: true);
    }
}
