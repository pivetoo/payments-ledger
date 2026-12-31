using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

public sealed class LedgerAccountRow
{
    public required Guid Id { get; init; }

    public required AccountCode Code { get; init; }

    public required AccountType Type { get; init; }

    public required Guid? MerchantId { get; init; }

    public required Currency Currency { get; init; }
}

public sealed class LedgerJournalRow
{
    public required Guid Id { get; init; }

    public required JournalEventType EventType { get; init; }

    public required Guid SourceId { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public List<LedgerEntryRow> Entries { get; init; } = [];
}

public sealed class LedgerEntryRow
{
    public required Guid Id { get; init; }

    public Guid JournalId { get; init; }

    public required Guid AccountId { get; init; }

    public required EntryDirection Direction { get; init; }

    public required long Amount { get; init; }

    public required Currency Currency { get; init; }
}
