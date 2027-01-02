using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

public sealed record EntryDetails(
    AccountCode Account, Guid? MerchantId, EntryDirection Direction, long Amount, Currency Currency);

/// <param name="PaymentId">The payment itself, or the payment of the refund.</param>
public sealed record JournalDetails(LedgerJournalRow Journal, Guid PaymentId, IReadOnlyList<EntryDetails> Entries);

public sealed class LedgerReader(PaymentsDbContext context)
{
    /// <summary>Returns journals with their entries, newest first.</summary>
    /// <param name="paymentId">Only the journals of this payment and its refunds.</param>
    /// <param name="before">Only journals recorded before this one.</param>
    public async Task<IReadOnlyList<JournalDetails>> ListJournalsAsync(
        Guid? paymentId, Guid? before, int count, CancellationToken cancellationToken)
    {
        var query = context.LedgerJournals.AsNoTracking();

        if (paymentId is not null)
        {
            var sourceIds = await context.Refunds.Where(refund => refund.PaymentId == paymentId)
                .Select(refund => refund.Id).ToListAsync(cancellationToken);
            sourceIds.Add(paymentId.Value);
            query = query.Where(journal => sourceIds.Contains(journal.SourceId));
        }

        if (before is not null)
        {
            query = query.Where(journal => journal.Id < before);
        }

        var journals = await query.Include(journal => journal.Entries)
            .OrderByDescending(journal => journal.Id).Take(count).ToListAsync(cancellationToken);

        var journalSources = journals.Select(journal => journal.SourceId).ToArray();
        var refundPayments = await context.Refunds.Where(refund => journalSources.Contains(refund.Id))
            .ToDictionaryAsync(refund => refund.Id, refund => refund.PaymentId, cancellationToken);

        var accountIds = journals.SelectMany(journal => journal.Entries).Select(entry => entry.AccountId)
            .Distinct().ToArray();
        var accounts = await context.LedgerAccounts.AsNoTracking().Where(account => accountIds.Contains(account.Id))
            .ToDictionaryAsync(account => account.Id, cancellationToken);

        return [.. journals.Select(journal => new JournalDetails(
            journal,
            refundPayments.GetValueOrDefault(journal.SourceId, journal.SourceId),
            [.. journal.Entries.Select(Describe).OrderBy(entry => entry.Direction).ThenBy(entry => entry.Account)]))];

        EntryDetails Describe(LedgerEntryRow entry)
        {
            var account = accounts[entry.AccountId];
            return new EntryDetails(account.Code, account.MerchantId, entry.Direction, entry.Amount, entry.Currency);
        }
    }
}
