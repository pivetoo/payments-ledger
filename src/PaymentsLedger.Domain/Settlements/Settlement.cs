using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Domain.Settlements;

public enum SettlementResult
{
    /// <summary>Amount and currency agree, so this line settled the payment or refund.</summary>
    Matched = 1,

    AmountMismatch,

    /// <summary>No successful payment or refund has this reference yet. Checked again by later imports.</summary>
    MissingInLedger,

    /// <summary>An earlier line settled the same payment or refund.</summary>
    AlreadySettled
}

/// <summary>An imported settlement file.</summary>
public sealed class Settlement
{
    private Settlement()
    {
    }

    public Settlement(
        string provider, byte[] fileHash, IEnumerable<SettlementEntry> entries, DateTimeOffset importedAt)
    {
        Id = Guid.CreateVersion7(importedAt);
        Provider = provider;
        FileHash = fileHash;
        ImportedAt = importedAt;
        Lines = entries.Select(entry => new SettlementLine(Id, entry)).ToList();
    }

    public Guid Id { get; private set; }

    public string Provider { get; private set; } = null!;

    /// <summary>SHA-256 of the exact content, which identifies a file that was already imported.</summary>
    public byte[] FileHash { get; private set; } = null!;

    public DateTimeOffset ImportedAt { get; private set; }

    public List<SettlementLine> Lines { get; private set; } = [];
}

public sealed class SettlementLine
{
    private SettlementLine()
    {
    }

    internal SettlementLine(Guid settlementId, SettlementEntry entry)
    {
        Id = Guid.CreateVersion7();
        SettlementId = settlementId;
        LineNumber = entry.LineNumber;
        GatewayReference = entry.GatewayReference;
        Type = entry.Type;
        GrossAmount = entry.GrossAmount;
        FeeAmount = entry.FeeAmount;
        NetAmount = entry.NetAmount;
        Currency = entry.Currency;
        SettledAt = entry.SettledAt;
    }

    public Guid Id { get; private set; }

    public Guid SettlementId { get; private set; }

    public int LineNumber { get; private set; }

    public string GatewayReference { get; private set; } = null!;

    public SettlementLineType Type { get; private set; }

    public long GrossAmount { get; private set; }

    public long FeeAmount { get; private set; }

    public long NetAmount { get; private set; }

    public Currency Currency { get; private set; }

    public DateTimeOffset SettledAt { get; private set; }

    public SettlementResult Result { get; private set; } = SettlementResult.MissingInLedger;

    /// <summary>The payment or refund with this reference, if it is known.</summary>
    public Guid? OperationId { get; private set; }

    public void SetResult(SettlementResult result, Guid? operationId)
    {
        if (Result != SettlementResult.MissingInLedger)
        {
            throw new InvalidOperationException($"Settlement line {Id} already has the result {Result}.");
        }

        Result = result;
        OperationId = operationId;
    }
}
