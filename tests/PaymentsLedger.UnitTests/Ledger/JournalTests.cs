using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.UnitTests.Ledger;

public class JournalTests
{
    private static readonly AccountKey Cash = AccountKey.Platform(AccountCode.Cash, Currency.BRL);
    private static readonly AccountKey CashInDollars = AccountKey.Platform(AccountCode.Cash, Currency.USD);
    private static readonly AccountKey Receivable = AccountKey.Platform(AccountCode.GatewayReceivable, Currency.BRL);

    [Fact]
    public void Accepts_balanced_postings()
    {
        var journal = Create(new(Cash, EntryDirection.Debit, 100), new(Receivable, EntryDirection.Credit, 100));

        Assert.Equal(2, journal.Postings.Count);
    }

    [Fact]
    public void Rejects_debits_that_differ_from_credits() =>
        Assert.Throws<UnbalancedJournalException>(() =>
            Create(new(Cash, EntryDirection.Debit, 100), new(Receivable, EntryDirection.Credit, 99)));

    [Fact]
    public void Rejects_amounts_that_only_balance_across_currencies() =>
        Assert.Throws<UnbalancedJournalException>(() =>
            Create(new(CashInDollars, EntryDirection.Debit, 100), new(Receivable, EntryDirection.Credit, 100)));

    [Fact]
    public void Rejects_a_journal_without_postings() =>
        Assert.Throws<UnbalancedJournalException>(() => Create());

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void Rejects_amounts_that_are_not_positive(long amount) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Posting(Cash, EntryDirection.Debit, amount));

    [Fact]
    public void Merchant_payable_requires_a_merchant() =>
        Assert.Throws<ArgumentException>(() => AccountKey.Platform(AccountCode.MerchantPayable, Currency.BRL));

    private static Journal Create(params Posting[] postings) =>
        new(JournalEventType.PaymentSettled, Guid.CreateVersion7(), DateTimeOffset.UtcNow, postings);
}
