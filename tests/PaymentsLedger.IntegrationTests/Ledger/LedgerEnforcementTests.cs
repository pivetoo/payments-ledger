using Npgsql;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.IntegrationTests.Ledger;

/// <summary>Uses plain SQL on purpose: these rules must hold even when the application is bypassed.</summary>
public sealed class LedgerEnforcementTests(PostgresFixture postgres) : LedgerTestBase(postgres)
{
    private readonly Guid _journalId = Guid.CreateVersion7();

    [Fact]
    public async Task Accepts_a_balanced_journal()
    {
        await SeedAccountsAsync();

        await ExecuteInTransactionAsync(InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 100));

        Assert.Equal(1L, await CountAsync($"ledger_journals WHERE id = '{_journalId}'"));
    }

    [Fact]
    public async Task Rejects_an_unbalanced_journal_at_commit()
    {
        await SeedAccountsAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation,
            InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 99));

        Assert.Equal(0L, await CountAsync($"ledger_journals WHERE id = '{_journalId}'"));
    }

    [Fact]
    public async Task Rejects_a_journal_without_entries() =>
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, InsertJournal());

    [Fact]
    public async Task Rejects_a_journal_that_only_balances_across_currencies()
    {
        await SeedAccountsAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation,
            InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 100, "USD"));
    }

    [Fact]
    public async Task Rejects_entries_that_unbalance_a_journal_after_an_early_check()
    {
        await SeedAccountsAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation,
            InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 100),
            "SET CONSTRAINTS ALL IMMEDIATE", "SET CONSTRAINTS ALL DEFERRED",
            InsertEntry("debit", 1));
    }

    [Fact]
    public async Task Accepts_entries_added_after_a_savepoint()
    {
        await SeedAccountsAsync();

        await ExecuteInTransactionAsync(
            InsertJournal(), InsertEntry("debit", 100), "SAVEPOINT s", InsertEntry("credit", 100));

        Assert.Equal(2L, await CountAsync($"ledger_entries WHERE journal_id = '{_journalId}'"));
    }

    [Fact]
    public async Task Rejects_balanced_entries_added_to_a_committed_journal()
    {
        await SeedAccountsAsync();
        await ExecuteInTransactionAsync(InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 100));

        await AssertRejectedAsync(PostgresErrorCodes.ObjectNotInPrerequisiteState,
            InsertEntry("debit", 50), InsertEntry("credit", 50));
    }

    [Theory]
    [InlineData("ledger_entries", "UPDATE ledger_entries SET amount = amount + 1")]
    [InlineData("ledger_entries", "DELETE FROM ledger_entries")]
    [InlineData("ledger_entries", "TRUNCATE ledger_entries")]
    [InlineData("ledger_entries",
        "INSERT INTO ledger_entries SELECT * FROM ledger_entries ON CONFLICT (id) DO UPDATE SET amount = 1")]
    [InlineData("ledger_journals", "UPDATE ledger_journals SET occurred_at = now()")]
    [InlineData("ledger_journals", "DELETE FROM ledger_journals")]
    [InlineData("ledger_journals", "TRUNCATE ledger_journals CASCADE")]
    [InlineData("ledger_accounts", "UPDATE ledger_accounts SET code = 'cash' WHERE code = 'gateway_receivable'")]
    [InlineData("ledger_accounts", "DELETE FROM ledger_accounts")]
    [InlineData("ledger_accounts", "TRUNCATE ledger_accounts CASCADE")]
    public async Task Rejects_changes_to_posted_records(string table, string sql)
    {
        await PostAsync(PaymentSucceeded());

        var exception = await AssertRejectedAsync(PostgresErrorCodes.ObjectNotInPrerequisiteState, sql);

        Assert.StartsWith($"{table} is append-only", exception.MessageText);
        Assert.Equal(9_600, await GetBalanceAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL)));
    }

    [Fact]
    public async Task Temporary_tables_cannot_hide_an_unbalanced_journal()
    {
        await SeedAccountsAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation,
            InsertJournal(),
            "CREATE TEMP TABLE ledger_entries (journal_id uuid, currency text, direction text, amount bigint)",
            $"INSERT INTO pg_temp.ledger_entries VALUES ('{_journalId}', 'BRL', 'debit', 0)",
            InsertEntry("debit", 100).Replace("INTO ledger_entries", "INTO public.ledger_entries"));
    }

    [Fact]
    public async Task Temporary_tables_cannot_reopen_a_committed_journal()
    {
        await SeedAccountsAsync();
        await ExecuteInTransactionAsync(InsertJournal(), InsertEntry("debit", 100), InsertEntry("credit", 100));

        await AssertRejectedAsync(PostgresErrorCodes.ObjectNotInPrerequisiteState,
            $"""
            CREATE TEMP TABLE ledger_journals AS
            SELECT '{_journalId}'::uuid AS id, pg_current_xact_id() AS created_in_transaction
            """,
            InsertEntry("debit", 50), InsertEntry("credit", 50));
    }

    [Fact]
    public async Task Rejects_an_account_whose_type_does_not_match_its_code() =>
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation,
            """
            INSERT INTO ledger_accounts (id, code, type, currency)
            VALUES (gen_random_uuid(), 'cash', 'revenue', 'BRL')
            """);

    [Fact]
    public async Task Rejects_an_entry_in_another_currency_than_its_account()
    {
        await SeedAccountsAsync();
        var entry = InsertEntry("debit", 100).Replace(", currency FROM", ", 'USD' FROM");

        await AssertRejectedAsync(PostgresErrorCodes.ForeignKeyViolation, InsertJournal(), entry);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Rejects_amounts_that_are_not_positive(long amount)
    {
        await SeedAccountsAsync();

        var exception = await AssertRejectedAsync(
            PostgresErrorCodes.CheckViolation, InsertJournal(), InsertEntry("debit", amount));

        Assert.Equal("ck_ledger_entries_amount", exception.ConstraintName);
    }

    private Task SeedAccountsAsync() => ExecuteInTransactionAsync(
        """
        INSERT INTO ledger_accounts (id, code, type, currency)
        VALUES (gen_random_uuid(), 'cash', 'asset', 'BRL'), (gen_random_uuid(), 'cash', 'asset', 'USD')
        """);

    private string InsertJournal() =>
        $"""
        INSERT INTO ledger_journals (id, event_type, source_id, occurred_at)
        VALUES ('{_journalId}', 'payment_settled', gen_random_uuid(), now())
        """;

    private string InsertEntry(string direction, long amount, string currency = "BRL") =>
        $"""
        INSERT INTO ledger_entries (id, journal_id, account_id, direction, amount, currency)
        SELECT gen_random_uuid(), '{_journalId}', id, '{direction}', {amount}, currency FROM ledger_accounts
        WHERE code = 'cash' AND currency = '{currency}'
        """;

    private async Task ExecuteInTransactionAsync(params string[] statements)
    {
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);

        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        await transaction.CommitAsync(CancellationToken);
    }

    private async Task<PostgresException> AssertRejectedAsync(string sqlState, params string[] statements)
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteInTransactionAsync(statements));

        Assert.Equal(sqlState, exception.SqlState);
        return exception;
    }

    private async Task<long> CountAsync(string source)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {source}", connection);
        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }
}
