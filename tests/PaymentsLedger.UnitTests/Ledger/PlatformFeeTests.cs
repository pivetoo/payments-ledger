using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.UnitTests.Ledger;

public class PlatformFeeTests
{
    [Theory]
    [InlineData(10_000, 400, 400)]
    [InlineData(1, 400, 0)]
    [InlineData(12, 400, 0)] // 0.48 rounds down
    [InlineData(13, 400, 1)] // 0.52 rounds up
    [InlineData(1, 5_000, 1)] // exactly 0.5 rounds up
    [InlineData(10_000, 0, 0)]
    [InlineData(10_000, 10_000, 10_000)]
    [InlineData(long.MaxValue, 10_000, long.MaxValue)]
    public void Rounds_half_a_cent_up(long amount, int feeBps, long expected) =>
        Assert.Equal(expected, PlatformFee.Calculate(amount, feeBps));

    [Theory]
    [InlineData(0, 400)]
    [InlineData(-1, 400)]
    [InlineData(100, -1)]
    [InlineData(100, 10_001)]
    public void Rejects_invalid_input(long amount, int feeBps) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformFee.Calculate(amount, feeBps));
}
