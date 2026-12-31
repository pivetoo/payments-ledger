namespace PaymentsLedger.Domain.Ledger;

public static class PlatformFee
{
    public const int MaxBasisPoints = 10_000;

    /// <summary>Calculates the fee in minor units, rounding half a cent up.</summary>
    public static long Calculate(long amount, int feeBasisPoints)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        ArgumentOutOfRangeException.ThrowIfNegative(feeBasisPoints);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(feeBasisPoints, MaxBasisPoints);

        // Int128 keeps the multiplication from overflowing on large amounts.
        return (long)(((Int128)amount * feeBasisPoints + MaxBasisPoints / 2) / MaxBasisPoints);
    }
}
