namespace PaymentsLedger.Domain.Ledger;

public enum JournalEventType
{
    PaymentSucceeded = 1,
    PaymentSettled,
    RefundSucceeded,
    RefundSettled
}

/// <summary>A set of postings that always balances. An unbalanced journal cannot be constructed.</summary>
public sealed class Journal
{
    public Journal(
        JournalEventType eventType, Guid sourceId, DateTimeOffset occurredAt, IEnumerable<Posting> postings)
    {
        EventType = eventType;
        SourceId = sourceId;
        OccurredAt = occurredAt;
        Postings = postings.ToArray();

        EnsureBalanced();
    }

    public JournalEventType EventType { get; }

    /// <summary>The payment or refund this journal belongs to.</summary>
    public Guid SourceId { get; }

    public DateTimeOffset OccurredAt { get; }

    public IReadOnlyList<Posting> Postings { get; }

    private void EnsureBalanced()
    {
        if (Postings.Count == 0)
        {
            throw new UnbalancedJournalException("A journal needs at least one debit and one credit.");
        }

        foreach (var group in Postings.GroupBy(posting => posting.Account.Currency))
        {
            var debits = Total(group, EntryDirection.Debit);
            var credits = Total(group, EntryDirection.Credit);

            if (debits != credits)
            {
                throw new UnbalancedJournalException($"Debits ({debits}) and credits ({credits}) differ in {group.Key}.");
            }
        }
    }

    // Sum is a checked operation, so an overflow throws instead of wrapping around.
    private static long Total(IEnumerable<Posting> postings, EntryDirection direction) =>
        postings.Where(posting => posting.Direction == direction).Sum(posting => posting.Amount);
}

public sealed class UnbalancedJournalException(string message) : Exception(message);
