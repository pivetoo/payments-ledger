namespace PaymentsLedger.Domain.Ledger;

public enum EntryDirection
{
    Debit = 1,
    Credit
}

public sealed record Posting
{
    public Posting(AccountKey account, EntryDirection direction, long amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        Account = account;
        Direction = direction;
        Amount = amount;
    }

    public AccountKey Account { get; }

    public EntryDirection Direction { get; }

    /// <summary>Always positive, in minor units of the account's currency.</summary>
    public long Amount { get; }
}
