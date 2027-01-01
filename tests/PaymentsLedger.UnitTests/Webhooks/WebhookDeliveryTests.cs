using PaymentsLedger.Domain.Webhooks;

namespace PaymentsLedger.UnitTests.Webhooks;

public class WebhookDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2),
        TimeSpan.FromHours(4), TimeSpan.FromHours(7), TimeSpan.FromHours(10)
    ];

    [Fact]
    public void A_new_delivery_is_due_immediately()
    {
        var delivery = Create();

        Assert.Equal(DeliveryStatus.Pending, delivery.Status);
        Assert.Equal(Now, delivery.NextAttemptAt);
        Assert.Equal(0, delivery.Attempts);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    [InlineData(299)]
    public void Any_2xx_delivers(int code)
    {
        var delivery = Create();

        delivery.RecordAttempt(code, Now, jitter: 0);

        AssertState(delivery, DeliveryStatus.Delivered, attempts: 1, code, next: null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(199)]
    [InlineData(302)]
    [InlineData(410)]
    [InlineData(500)]
    public void Anything_else_is_tried_again(int? code)
    {
        var delivery = Create();

        delivery.RecordAttempt(code, Now, jitter: 0);

        AssertState(delivery, DeliveryStatus.Pending, attempts: 1, code, Now + Delays[0]);
    }

    [Fact]
    public void Fails_after_eight_attempts_with_growing_delays()
    {
        var delivery = Create();

        foreach (var delay in Delays)
        {
            delivery.RecordAttempt(500, Now, jitter: 0);
            Assert.Equal(Now + delay, delivery.NextAttemptAt);
        }

        delivery.RecordAttempt(503, Now, jitter: 0);

        AssertState(delivery, DeliveryStatus.Failed, attempts: 8, 503, next: null);
    }

    [Fact]
    public void Jitter_adds_up_to_ten_percent()
    {
        var delivery = Create();

        delivery.RecordAttempt(500, Now, jitter: 0.5);

        Assert.Equal(Now + TimeSpan.FromSeconds(63), delivery.NextAttemptAt);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public void A_manual_retry_makes_one_attempt(int secondCode)
    {
        var delivery = Create();
        delivery.RecordAttempt(200, Now, jitter: 0);
        var later = Now.AddDays(1);

        delivery.Retry(later);

        AssertState(delivery, DeliveryStatus.Pending, attempts: 1, 200, later);
        delivery.RecordAttempt(secondCode, later, jitter: 0);
        AssertState(
            delivery, secondCode == 200 ? DeliveryStatus.Delivered : DeliveryStatus.Failed, attempts: 2, secondCode,
            next: null);
    }

    [Fact]
    public void A_pending_delivery_cannot_be_retried() =>
        Assert.Throws<InvalidOperationException>(() => Create().Retry(Now));

    [Fact]
    public void A_finished_delivery_accepts_no_result()
    {
        var delivery = Create();
        delivery.RecordAttempt(200, Now, jitter: 0);

        Assert.Throws<InvalidOperationException>(() => delivery.RecordAttempt(500, Now, jitter: 0));
    }

    private static WebhookDelivery Create() =>
        WebhookDelivery.Create(Guid.NewGuid(), Guid.NewGuid(), "payment.succeeded", "{}", Now);

    private static void AssertState(
        WebhookDelivery delivery, DeliveryStatus status, int attempts, int? code, DateTimeOffset? next) =>
        Assert.Equal(
            (status, attempts, code, next),
            (delivery.Status, delivery.Attempts, delivery.LastResponseCode, delivery.NextAttemptAt));
}
