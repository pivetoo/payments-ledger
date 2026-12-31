using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.UnitTests.Payments;

public class PaymentTests
{
    private static readonly Merchant Merchant = new(Guid.CreateVersion7(), "Acme", feeBps: 400);
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void Starts_pending_with_the_fee_fixed_at_creation()
    {
        var payment = Create();

        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(Merchant.Id, payment.MerchantId);
        Assert.Equal(400, payment.FeeAmount);
        Assert.Equal(0, payment.RefundedAmount);
        Assert.Equal(Now, payment.CreatedAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Payment.MaxAmount + 1)]
    public void Rejects_amounts_outside_the_limits(long amount) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(amount: amount));

    [Theory]
    [InlineData("4242424242424242")]
    [InlineData("tok_")]
    [InlineData("tok_4242424242424242")]
    [InlineData("tok_with space")]
    [InlineData("tok_success\n")]
    public void Rejects_anything_that_is_not_a_test_token(string token) =>
        Assert.Throws<ArgumentException>(() => Create(token: token));

    private static Payment Create(long amount = 10_000, string token = "tok_success") =>
        Payment.Create(Merchant, amount, Currency.BRL, "order-1", token, Now);
}
