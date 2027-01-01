using Microsoft.EntityFrameworkCore;
using Npgsql;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Settlements;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Infrastructure.Settlements;

public abstract record SettlementImport;

/// <param name="EarlierLinesResolved">Lines of earlier files that were missing in the ledger and no longer are.</param>
public sealed record ImportedSettlement(Settlement Settlement, int EarlierLinesResolved) : SettlementImport;

/// <summary>The same file was imported before, as this settlement.</summary>
public sealed record RepeatedSettlement(Guid SettlementId) : SettlementImport;

/// <summary>Another import did not finish in time. Nothing was changed.</summary>
public sealed record BusySettlement : SettlementImport;

/// <summary>
/// Compares a settlement file with the payments and refunds, and posts what agrees. Differences are only recorded:
/// deciding what to do about them is up to a person.
/// </summary>
public sealed class SettlementImporter(
    PaymentsDbContext context, LedgerWriter ledger, TimeProvider timeProvider, SettlementOptions options)
{
    /// <summary>A large file takes longer than usual.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private sealed record Operation(Guid Id, string GatewayReference, long Amount, Currency Currency);

    public async Task<SettlementImport> ImportAsync(
        string provider, byte[] fileHash, IReadOnlyList<SettlementEntry> entries, CancellationToken cancellationToken)
    {
        context.Database.SetCommandTimeout(CommandTimeout);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        if (!await TryLockAsync(cancellationToken))
        {
            return new BusySettlement();
        }

        var repeatedId = await context.Settlements.Where(row => row.FileHash == fileHash)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(cancellationToken);

        if (repeatedId is not null)
        {
            return new RepeatedSettlement(repeatedId.Value);
        }

        var settlement = new Settlement(provider, fileHash, entries, timeProvider.GetUtcNow());

        // A payment recovered after a timeout can be in a file before its success is recorded here.
        var earlierLines = await context.SettlementLines
            .Where(line => line.Result == SettlementResult.MissingInLedger)
            .Join(
                context.Settlements.Where(row => row.Provider == provider),
                line => line.SettlementId, row => row.Id, (line, _) => line)
            .OrderBy(line => line.SettlementId).ThenBy(line => line.LineNumber)
            .ToListAsync(cancellationToken);

        await EvaluateAsync(provider, [.. earlierLines, .. settlement.Lines], cancellationToken);

        context.Settlements.Add(settlement);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new ImportedSettlement(
            settlement, earlierLines.Count(line => line.Result != SettlementResult.MissingInLedger));
    }

    /// <summary>One import at a time, so that two files cannot settle the same payment.</summary>
    private async Task<bool> TryLockAsync(CancellationToken cancellationToken)
    {
        // The setting lasts until the transaction ends. Zero would mean waiting forever.
        var wait = $"{Math.Max(1, (long)options.ImportWait.TotalMilliseconds)}ms";

        try
        {
            await context.Database.ExecuteSqlAsync(
                $"SELECT set_config('lock_timeout', {wait}, true)", cancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended('settlements', 0))", cancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"SELECT set_config('lock_timeout', '0', true)", cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }

    private async Task EvaluateAsync(
        string provider, List<SettlementLine> lines, CancellationToken cancellationToken)
    {
        var charges = await FindChargesAsync(provider, References(lines, SettlementLineType.Charge), cancellationToken);
        var refunds = await FindRefundsAsync(provider, References(lines, SettlementLineType.Refund), cancellationToken);
        var settled = await FindSettledAsync([.. charges.Values, .. refunds.Values], cancellationToken);
        var journals = new List<Journal>();

        foreach (var line in lines)
        {
            var operation = (line.Type == SettlementLineType.Charge ? charges : refunds)
                .GetValueOrDefault(line.GatewayReference);

            if (operation is null)
            {
                continue; // It stays missing in the ledger.
            }

            if (settled.Contains(operation.Id))
            {
                line.SetResult(SettlementResult.AlreadySettled, operation.Id);
            }
            else if (line.GrossAmount != operation.Amount || line.Currency != operation.Currency)
            {
                line.SetResult(SettlementResult.AmountMismatch, operation.Id);
            }
            else
            {
                line.SetResult(SettlementResult.Matched, operation.Id);
                settled.Add(operation.Id);
                journals.Add(line.Type == SettlementLineType.Charge
                    ? LedgerJournals.PaymentSettled(
                        operation.Id, line.GrossAmount, line.FeeAmount, line.Currency, line.SettledAt)
                    : LedgerJournals.RefundSettled(
                        operation.Id, line.GrossAmount, line.FeeAmount, line.Currency, line.SettledAt));
            }
        }

        await ledger.AddAsync(journals, cancellationToken);
    }

    private static string[] References(List<SettlementLine> lines, SettlementLineType type) =>
        [.. lines.Where(line => line.Type == type).Select(line => line.GatewayReference).Distinct()];

    private async Task<Dictionary<string, Operation>> FindChargesAsync(
        string provider, string[] references, CancellationToken cancellationToken) =>
        ByReference(await context.Payments
            .Where(payment => payment.Provider == provider && payment.Status == PaymentStatus.Succeeded
                && references.Contains(payment.GatewayReference!))
            .Select(payment => new Operation(
                payment.Id, payment.GatewayReference!, payment.Amount, payment.Currency))
            .ToListAsync(cancellationToken));

    private async Task<Dictionary<string, Operation>> FindRefundsAsync(
        string provider, string[] references, CancellationToken cancellationToken) =>
        ByReference(await context.Refunds
            .Where(refund => refund.Payment.Provider == provider && refund.Status == PaymentStatus.Succeeded
                && references.Contains(refund.GatewayReference!))
            .Select(refund => new Operation(
                refund.Id, refund.GatewayReference!, refund.Amount, refund.Payment.Currency))
            .ToListAsync(cancellationToken));

    // The database does not prevent two refunds with one reference. Only the first can be settled, and the report
    // shows the other one as missing in the settlement.
    private static Dictionary<string, Operation> ByReference(List<Operation> operations) =>
        operations.GroupBy(operation => operation.GatewayReference)
            .ToDictionary(group => group.Key, group => group.MinBy(operation => operation.Id)!);

    private async Task<HashSet<Guid>> FindSettledAsync(Operation[] operations, CancellationToken cancellationToken)
    {
        var ids = operations.Select(operation => operation.Id).ToArray();

        return await context.LedgerJournals
            .Where(journal => ids.Contains(journal.SourceId)
                && (journal.EventType == JournalEventType.PaymentSettled
                    || journal.EventType == JournalEventType.RefundSettled))
            .Select(journal => journal.SourceId)
            .ToHashSetAsync(cancellationToken);
    }
}
