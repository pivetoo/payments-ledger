using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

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
}

internal static class LedgerAccountQueries
{
    public static IQueryable<LedgerAccountRow> Matching(this IQueryable<LedgerAccountRow> rows, AccountKey account) =>
        rows.Where(row =>
            row.Code == account.Code && row.Currency == account.Currency && row.MerchantId == account.MerchantId);
}
