using Microsoft.EntityFrameworkCore;
using Npgsql;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Ledger;

public sealed class LedgerWriterTests(PostgresFixture postgres) : LedgerTestBase(postgres)
{
    [Fact]
    public async Task Balances_follow_a_payment_through_refund_and_settlement()
    {
        var (payment, refund, now) = (Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow);

        await PostAsync(PaymentSucceeded(payment));
        await PostAsync(LedgerJournals.RefundSucceeded(refund, MerchantId, 3_000, Currency.BRL, now));
        await PostAsync(
            LedgerJournals.PaymentSettled(payment, 10_000, 250, Currency.BRL, now),
            LedgerJournals.RefundSettled(refund, 3_000, 0, Currency.BRL, now));

        Assert.Equal(6_600, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL)));
        Assert.Equal(400, await GetPlatformBalanceAsync(AccountCode.PlatformFeeRevenue));
        Assert.Equal(250, await GetPlatformBalanceAsync(AccountCode.GatewayFeeExpense));
        Assert.Equal(6_750, await GetPlatformBalanceAsync(AccountCode.Cash));
        Assert.Equal(0, await GetPlatformBalanceAsync(AccountCode.GatewayReceivable));
    }

    [Fact]
    public async Task Merchant_balance_can_become_negative()
    {
        await PostAsync(PaymentSucceeded());
        await PostAsync(LedgerJournals.RefundSucceeded(
            Guid.CreateVersion7(), MerchantId, 10_000, Currency.BRL, DateTimeOffset.UtcNow));

        Assert.Equal(-400, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL)));
    }

    [Fact]
    public async Task Currencies_have_separate_balances()
    {
        await PostAsync(PaymentSucceeded());

        Assert.Equal(0, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.USD)));
    }

    [Fact]
    public async Task The_same_event_cannot_be_posted_twice()
    {
        var payment = Guid.CreateVersion7();
        await PostAsync(PaymentSucceeded(payment));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => PostAsync(PaymentSucceeded(payment)));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, ((PostgresException)exception.InnerException!).SqlState);
        Assert.Equal(9_600, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL)));
    }

    [Fact]
    public async Task Concurrent_first_postings_share_the_same_accounts()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => PostAsync(PaymentSucceeded())));

        await using var context = CreateContext();
        Assert.Equal(3, await context.LedgerAccounts.CountAsync(CancellationToken));
        Assert.Equal(20 * 9_600, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL)));
    }

    [Fact]
    public async Task Transactions_that_create_the_same_accounts_in_opposite_order_do_not_deadlock()
    {
        for (var round = 0; round < 20; round++)
        {
            var merchantId = Guid.CreateVersion7();
            await using (var context = CreateContext())
            {
                context.Merchants.Add(new Merchant(merchantId, "Acme", feeBps: 400));
                await context.SaveChangesAsync(CancellationToken);
            }

            await Task.WhenAll(
                PostInOneTransactionAsync(merchantId, Currency.BRL, Currency.USD),
                PostInOneTransactionAsync(merchantId, Currency.USD, Currency.BRL));

            Assert.Equal(200, await GetBalanceAsync(AccountKey.ForMerchant(merchantId, Currency.BRL)));
            Assert.Equal(200, await GetBalanceAsync(AccountKey.ForMerchant(merchantId, Currency.USD)));
        }
    }

    private async Task PostInOneTransactionAsync(Guid merchantId, params Currency[] currencies)
    {
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);

        await new LedgerWriter(context).AddAsync(
            currencies.Select(currency => LedgerJournals.PaymentSucceeded(
                Guid.CreateVersion7(), merchantId, 100, 0, currency, DateTimeOffset.UtcNow)).ToArray(),
            CancellationToken);
        await context.SaveChangesAsync(CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }

    [Fact]
    public async Task A_rolled_back_transaction_leaves_no_journal()
    {
        await using (var context = CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
            await new LedgerWriter(context).AddAsync([PaymentSucceeded()], CancellationToken);
            await context.SaveChangesAsync(CancellationToken);
        }

        await using var verification = CreateContext();
        Assert.Equal(0, await verification.LedgerJournals.CountAsync(CancellationToken));
        Assert.Equal(0, await verification.LedgerEntries.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Migrations_match_the_model()
    {
        await using var context = CreateContext();

        Assert.False(context.Database.HasPendingModelChanges());
    }

    private Task<long> GetPlatformBalanceAsync(AccountCode code) =>
        GetBalanceAsync(AccountKey.Platform(code, Currency.BRL));
}
