using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

/// <summary>
/// Adds journals to the caller's unit of work. The caller saves and commits, so a journal is stored
/// together with the change that caused it.
/// </summary>
public sealed class LedgerWriter(PaymentsDbContext context)
{
    /// <remarks>
    /// Pass every journal of a transaction in a single call. Accounts that do not exist yet are created in a
    /// fixed order, which prevents deadlocks, but only within one call.
    /// </remarks>
    public async Task AddAsync(IReadOnlyCollection<Journal> journals, CancellationToken cancellationToken = default)
    {
        var accountIds = await GetOrCreateAccountsAsync(journals, cancellationToken);

        context.LedgerJournals.AddRange(journals.Select(journal => new LedgerJournalRow
        {
            Id = Guid.CreateVersion7(),
            EventType = journal.EventType,
            SourceId = journal.SourceId,
            OccurredAt = journal.OccurredAt.ToUniversalTime(),
            Entries = journal.Postings.Select(posting => new LedgerEntryRow
            {
                Id = Guid.CreateVersion7(),
                AccountId = accountIds[posting.Account],
                Direction = posting.Direction,
                Amount = posting.Amount,
                Currency = posting.Account.Currency
            }).ToList()
        }));
    }

    private async Task<Dictionary<AccountKey, Guid>> GetOrCreateAccountsAsync(
        IReadOnlyCollection<Journal> journals, CancellationToken cancellationToken)
    {
        var ids = new Dictionary<AccountKey, Guid>();

        var accounts = journals.SelectMany(journal => journal.Postings).Select(posting => posting.Account).Distinct()
            .OrderBy(account => account.Code).ThenBy(account => account.Currency).ThenBy(account => account.MerchantId);

        foreach (var account in accounts)
        {
            ids[account] = await FindAsync(account, cancellationToken)
                ?? await CreateAsync(account, cancellationToken);
        }

        return ids;
    }

    private async Task<Guid> CreateAsync(AccountKey account, CancellationToken cancellationToken)
    {
        var code = EnumText<AccountCode>.ToText(account.Code);
        var type = EnumText<AccountType>.ToText(account.Code.GetAccountType());
        var currency = EnumText<Currency>.ToText(account.Currency);

        // If another transaction is creating the same account, this waits for it and then does nothing.
        await context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO ledger_accounts (id, code, type, merchant_id, currency)
            VALUES ({Guid.CreateVersion7()}, {code}, {type}, {account.MerchantId}, {currency})
            ON CONFLICT (code, merchant_id, currency) DO NOTHING
            """,
            cancellationToken);

        return await FindAsync(account, cancellationToken)
            ?? throw new InvalidOperationException($"Account {account} was not created.");
    }

    private Task<Guid?> FindAsync(AccountKey account, CancellationToken cancellationToken) =>
        context.LedgerAccounts.Matching(account)
            .Select(row => (Guid?)row.Id)
            .SingleOrDefaultAsync(cancellationToken);
}
