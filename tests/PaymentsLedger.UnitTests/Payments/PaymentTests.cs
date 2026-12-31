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

    [Fact]
    public void Moves_forward_from_pending_to_succeeded()
    {
        var payment = Create();

        payment.StartProcessing(Now.AddMinutes(1));
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.Equal(Now.AddMinutes(1), payment.NextCheckAt);

        payment.Succeed("ch_1");
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal("ch_1", payment.GatewayReference);
        Assert.Null(payment.NextCheckAt);
    }

    [Fact]
    public void Moves_forward_from_pending_to_failed()
    {
        var payment = Create();

        payment.StartProcessing(Now);
        payment.Fail("ch_1", "card_declined");

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("card_declined", payment.FailureCode);
        Assert.Null(payment.NextCheckAt);
    }

    [Fact]
    public void Never_skips_a_status_or_moves_back()
    {
        var pending = Create();
        Assert.Throws<InvalidPaymentTransitionException>(() => pending.Succeed("ch_1"));
        Assert.Throws<InvalidPaymentTransitionException>(() => pending.Fail("ch_1", "code"));

        var succeeded = Create();
        succeeded.StartProcessing(Now);
        succeeded.Succeed("ch_1");
        Assert.Throws<InvalidPaymentTransitionException>(() => succeeded.StartProcessing(Now));
        Assert.Throws<InvalidPaymentTransitionException>(() => succeeded.Succeed("ch_1"));
        Assert.Throws<InvalidPaymentTransitionException>(() => succeeded.Fail("ch_1", "code"));
        Assert.Equal(PaymentStatus.Succeeded, succeeded.Status);
    }

    [Fact]
    public void Checks_wait_longer_each_time_up_to_the_maximum()
    {
        var first = TimeSpan.FromMinutes(1);
        var maximum = TimeSpan.FromHours(1);
        var payment = Create();
        payment.StartProcessing(Now + first);

        var minutes = new List<double>();
        for (var i = 0; i < 8; i++)
        {
            payment.ScheduleNextCheck(Now, first, maximum);
            minutes.Add((payment.NextCheckAt!.Value - Now).TotalMinutes);
        }

        Assert.Equal([2, 4, 8, 16, 32, 60, 60, 60], minutes);
    }

    [Fact]
    public void Only_payments_in_processing_are_checked()
    {
        Assert.Throws<InvalidOperationException>(
            () => Create().ScheduleNextCheck(Now, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)));
    }

    private static Payment Create(long amount = 10_000, string token = "tok_success") =>
        Payment.Create(Merchant, amount, Currency.BRL, "order-1", token, "fake", Now);
}
