using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Domain.Merchants;

public sealed class Merchant
{
    public Merchant(Guid id, string name, int feeBps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(feeBps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(feeBps, PlatformFee.MaxBasisPoints);

        Id = id;
        Name = name;
        FeeBps = feeBps;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; }

    public int FeeBps { get; private set; }
}
