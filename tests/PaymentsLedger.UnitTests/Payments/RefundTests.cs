using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.UnitTests.Payments;

public class RefundTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Creating_a_refund_reserves_its_amount()
    {
        var payment = CreateSucceededPayment();

        var refund = Refund.Create(payment, 3_000, Now);

        Assert.Equal(PaymentStatus.Pending, refund.Status);
        Assert.Equal(payment.Id, refund.PaymentId);
        AssertAmounts(payment, refunded: 0, reserved: 3_000, refundable: 7_000);
    }

    [Fact]
    public void Success_moves_the_reserved_amount_to_the_refunded_amount()
    {
        var payment = CreateSucceededPayment();
        var refund = Refund.Create(payment, 3_000, Now);

        refund.StartProcessing(Now);
        refund.Succeed("re_1");

        AssertAmounts(payment, refunded: 3_000, reserved: 0, refundable: 7_000);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
    }

    [Fact]
    public void Failure_releases_the_reserved_amount_once()
    {
        var payment = CreateSucceededPayment();
        var refund = Refund.Create(payment, 3_000, Now);
        refund.StartProcessing(Now);

        refund.Fail("re_1", "declined");
        Assert.Throws<InvalidStatusTransitionException>(() => refund.Fail("re_1", "declined"));
        Assert.Throws<InvalidStatusTransitionException>(() => refund.Succeed("re_1"));

        AssertAmounts(payment, refunded: 0, reserved: 0, refundable: 10_000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(7_001)]
    [InlineData(long.MaxValue)]
    public void Never_exceeds_what_remains(long amount)
    {
        var payment = CreateSucceededPayment();
        Refund.Create(payment, 3_000, Now);

        Assert.Throws<ArgumentOutOfRangeException>(() => Refund.Create(payment, amount, Now));

        AssertAmounts(payment, refunded: 0, reserved: 3_000, refundable: 7_000);
    }

    [Fact]
    public void Only_succeeded_payments_can_be_refunded()
    {
        var payment = CreatePayment();
        Assert.Throws<InvalidOperationException>(() => Refund.Create(payment, 1, Now));

        payment.StartProcessing(Now);
        Assert.Throws<InvalidOperationException>(() => Refund.Create(payment, 1, Now));

        payment.Fail("ch_1", "declined");
        Assert.Throws<InvalidOperationException>(() => Refund.Create(payment, 1, Now));
    }

    [Fact]
    public void Random_refunds_never_exceed_the_payment()
    {
        var random = new Random(20270115);

        for (var run = 0; run < 200; run++)
        {
            var payment = CreateSucceededPayment();
            var open = new List<Refund>();
            long succeeded = 0;

            for (var step = 0; step < 50; step++)
            {
                if (payment.RefundableAmount > 0 && random.Next(2) == 0)
                {
                    var refund = Refund.Create(payment, random.NextInt64(1, payment.RefundableAmount + 1), Now);
                    refund.StartProcessing(Now);
                    open.Add(refund);
                }
                else if (open.Count > 0)
                {
                    var refund = open[random.Next(open.Count)];
                    open.Remove(refund);
                    if (random.Next(2) == 0)
                    {
                        refund.Succeed("re_1");
                        succeeded += refund.Amount;
                    }
                    else
                    {
                        refund.Fail(null, "declined");
                    }
                }

                Assert.Equal(succeeded, payment.RefundedAmount);
                Assert.Equal(open.Sum(refund => refund.Amount), payment.RefundReservedAmount);
                Assert.InRange(payment.RefundedAmount + payment.RefundReservedAmount, 0, payment.Amount);
            }
        }
    }

    private static void AssertAmounts(Payment payment, long refunded, long reserved, long refundable)
    {
        Assert.Equal(refunded, payment.RefundedAmount);
        Assert.Equal(reserved, payment.RefundReservedAmount);
        Assert.Equal(refundable, payment.RefundableAmount);
    }

    private static Payment CreatePayment() => Payment.Create(
        new Merchant(Guid.CreateVersion7(), "Acme", 400), 10_000, Currency.BRL, "order-1", "tok_success", "fake", Now);

    private static Payment CreateSucceededPayment()
    {
        var payment = CreatePayment();
        payment.StartProcessing(Now);
        payment.Succeed("ch_1");
        return payment;
    }
}
