using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

public sealed record MerchantBalance(Currency Currency, long Amount);

public sealed class LedgerBalances(PaymentsDbContext context)
{
    /// <summary>
    /// Returns the balance in minor units. It is positive on the account's normal side: debit for assets
    /// and expenses, credit for liabilities and revenue.
    /// </summary>
    public async Task<long> GetAsync(AccountKey account, CancellationToken cancellationToken = default)
    {
        var normalSide = account.Code.GetAccountType().GetNormalSide();

        return await context.LedgerAccounts.Matching(account)
            .Join(context.LedgerEntries, row => row.Id, entry => entry.AccountId, (_, entry) => entry)
            .SumAsync(entry => entry.Direction == normalSide ? entry.Amount : -entry.Amount, cancellationToken);
    }

    /// <summary>
    /// Returns what the platform owes the merchant, in each currency the merchant has used. It is negative
    /// when the merchant owes the platform.
    /// </summary>
    public async Task<IReadOnlyList<MerchantBalance>> GetForMerchantAsync(
        Guid merchantId, CancellationToken cancellationToken) =>
        await context.LedgerAccounts
            .Where(row => row.Code == AccountCode.MerchantPayable && row.MerchantId == merchantId)
            .Join(context.LedgerEntries, row => row.Id, entry => entry.AccountId, (_, entry) => entry)
            .GroupBy(entry => entry.Currency)
            .Select(group => new MerchantBalance(
                group.Key,
                group.Sum(entry => entry.Direction == EntryDirection.Credit ? entry.Amount : -entry.Amount)))
            .ToListAsync(cancellationToken);
}

internal static class LedgerAccountQueries
{
    public static IQueryable<LedgerAccountRow> Matching(this IQueryable<LedgerAccountRow> rows, AccountKey account) =>
        rows.Where(row =>
            row.Code == account.Code && row.Currency == account.Currency && row.MerchantId == account.MerchantId);
}
