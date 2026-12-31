using Npgsql;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Ledger;

[Collection(PostgresCollection.Name)]
[Trait("Requires", "Docker")]
public abstract class LedgerTestBase(PostgresFixture postgres) : IAsyncLifetime
{
    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    protected string ConnectionString { get; private set; } = null!;

    protected Guid MerchantId { get; } = Guid.CreateVersion7();

    public async ValueTask InitializeAsync()
    {
        ConnectionString = await postgres.CreateDatabaseAsync();

        await using var context = CreateContext();
        context.Merchants.Add(new Merchant(MerchantId, "Acme", feeBps: 400));
        await context.SaveChangesAsync(CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected PaymentsDbContext CreateContext() => PostgresFixture.CreateContext(ConnectionString);

    protected async Task PostAsync(params Journal[] journals)
    {
        await using var context = CreateContext();
        await new LedgerWriter(context).AddAsync(journals, CancellationToken);
        await context.SaveChangesAsync(CancellationToken);
    }

    protected async Task<long> GetBalanceAsync(AccountKey account)
    {
        await using var context = CreateContext();
        return await new LedgerBalances(context).GetAsync(account, CancellationToken);
    }

    protected Journal PaymentSucceeded(Guid? paymentId = null, long amount = 10_000, long fee = 400) =>
        LedgerJournals.PaymentSucceeded(
            paymentId ?? Guid.CreateVersion7(), MerchantId, amount, fee, Currency.BRL, DateTimeOffset.UtcNow);

    protected async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }
}
