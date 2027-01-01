using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Settlements;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Infrastructure.Settlements;

/// <param name="ExpectedWithin">How long after its success an operation should be in a settlement file.</param>
/// <param name="ImportWait">How long an import waits for another one to finish.</param>
public sealed record SettlementOptions(TimeSpan ExpectedWithin, TimeSpan ImportWait);

/// <summary>A successful payment or refund that is in no settlement file.</summary>
public sealed record UnsettledOperation
{
    // Properties and not a constructor, which Entity Framework could not sort by.
    public required SettlementLineType Type { get; init; }

    public required Guid Id { get; init; }

    public required Guid PaymentId { get; init; }

    public required string GatewayReference { get; init; }

    public required long Amount { get; init; }

    public required Currency Currency { get; init; }

    public required DateTimeOffset SucceededAt { get; init; }
}

/// <summary>A line that did not match, with what we have recorded for the same reference, if anything.</summary>
public sealed record Discrepancy(SettlementLine Line, Guid? PaymentId, long? ExpectedAmount, Currency? ExpectedCurrency);

public sealed record Reconciliation(
    Settlement Settlement, IReadOnlyDictionary<SettlementResult, int> Counts, IReadOnlyList<Discrepancy> Discrepancies,
    int UnsettledCount, IReadOnlyList<UnsettledOperation> Unsettled);

public sealed class ReconciliationReader(
    PaymentsDbContext context, TimeProvider timeProvider, SettlementOptions options)
{
    /// <summary>The oldest ones are listed first, and the count includes all of them.</summary>
    public const int MaxUnsettled = 1_000;

    public async Task<Reconciliation?> ReadAsync(Guid settlementId, CancellationToken cancellationToken)
    {
        var settlement = await context.Settlements.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == settlementId, cancellationToken);

        if (settlement is null)
        {
            return null;
        }

        var counts = await context.SettlementLines.Where(line => line.SettlementId == settlementId)
            .GroupBy(line => line.Result)
            .Select(group => new { Result = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Result, row => row.Count, cancellationToken);

        var unsettledCharges = UnsettledCharges(settlement.Provider);
        var unsettledRefunds = UnsettledRefunds(settlement.Provider);
        var unsettled = (await TakeOldestAsync(unsettledCharges, cancellationToken))
            .Concat(await TakeOldestAsync(unsettledRefunds, cancellationToken))
            .OrderBy(operation => operation.SucceededAt).ThenBy(operation => operation.Id)
            .Take(MaxUnsettled).ToList();

        return new Reconciliation(
            settlement, counts, await FindDiscrepanciesAsync(settlementId, cancellationToken),
            await unsettledCharges.CountAsync(cancellationToken) + await unsettledRefunds.CountAsync(cancellationToken),
            unsettled);
    }

    private async Task<List<Discrepancy>> FindDiscrepanciesAsync(Guid settlementId, CancellationToken cancellationToken)
    {
        var rows = await (
            from line in context.SettlementLines.AsNoTracking()
            where line.SettlementId == settlementId && line.Result != SettlementResult.Matched
            join payment in context.Payments on line.OperationId equals payment.Id into payments
            from payment in payments.DefaultIfEmpty()
            join refund in context.Refunds on line.OperationId equals refund.Id into refunds
            from refund in refunds.DefaultIfEmpty()
            orderby line.LineNumber
            select new
            {
                Line = line,
                PaymentId = payment != null ? payment.Id : (Guid?)refund!.PaymentId,
                Amount = payment != null ? payment.Amount : (long?)refund!.Amount,
                Currency = payment != null ? payment.Currency : (Currency?)refund!.Payment.Currency
            }).ToListAsync(cancellationToken);

        return rows.ConvertAll(row => new Discrepancy(row.Line, row.PaymentId, row.Amount, row.Currency));
    }

    private static Task<List<UnsettledOperation>> TakeOldestAsync(
        IQueryable<UnsettledOperation> operations, CancellationToken cancellationToken) =>
        operations.OrderBy(operation => operation.SucceededAt).ThenBy(operation => operation.Id)
            .Take(MaxUnsettled).ToListAsync(cancellationToken);

    private IQueryable<UnsettledOperation> UnsettledCharges(string provider)
    {
        var cutoff = timeProvider.GetUtcNow() - options.ExpectedWithin;

        return
            from payment in context.Payments
            where payment.Provider == provider && payment.Status == PaymentStatus.Succeeded
            join journal in context.LedgerJournals on payment.Id equals journal.SourceId
            where journal.EventType == JournalEventType.PaymentSucceeded && journal.OccurredAt < cutoff
                && !LinesOf(provider, SettlementLineType.Charge)
                    .Any(line => line.OperationId == payment.Id
                        || (line.OperationId == null && line.GatewayReference == payment.GatewayReference))
            select new UnsettledOperation
            {
                Type = SettlementLineType.Charge,
                Id = payment.Id,
                PaymentId = payment.Id,
                GatewayReference = payment.GatewayReference!,
                Amount = payment.Amount,
                Currency = payment.Currency,
                SucceededAt = journal.OccurredAt
            };
    }

    private IQueryable<UnsettledOperation> UnsettledRefunds(string provider)
    {
        var cutoff = timeProvider.GetUtcNow() - options.ExpectedWithin;

        return
            from refund in context.Refunds
            where refund.Payment.Provider == provider && refund.Status == PaymentStatus.Succeeded
            join journal in context.LedgerJournals on refund.Id equals journal.SourceId
            where journal.EventType == JournalEventType.RefundSucceeded && journal.OccurredAt < cutoff
                && !LinesOf(provider, SettlementLineType.Refund)
                    .Any(line => line.OperationId == refund.Id
                        || (line.OperationId == null && line.GatewayReference == refund.GatewayReference))
            select new UnsettledOperation
            {
                Type = SettlementLineType.Refund,
                Id = refund.Id,
                PaymentId = refund.PaymentId,
                GatewayReference = refund.GatewayReference!,
                Amount = refund.Amount,
                Currency = refund.Payment.Currency,
                SucceededAt = journal.OccurredAt
            };
    }

    // A line without an operation was imported before the success was recorded, and the next import resolves it.
    private IQueryable<SettlementLine> LinesOf(string provider, SettlementLineType type) =>
        from line in context.SettlementLines
        join settlement in context.Settlements on line.SettlementId equals settlement.Id
        where settlement.Provider == provider && line.Type == type
        select line;
}
