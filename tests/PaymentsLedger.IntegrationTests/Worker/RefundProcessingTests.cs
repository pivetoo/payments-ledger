using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Worker.Recovery;

namespace PaymentsLedger.IntegrationTests.Worker;

public sealed class RefundProcessingTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private static readonly Dictionary<string, string?> Fast = new()
    {
        ["Worker:GatewayTimeout"] = "00:00:00.500",
        ["Worker:FirstCheckDelay"] = "00:00:02",
        ["Worker:SweepInterval"] = "00:00:00.100"
    };

    [Theory]
    [InlineData("tok_success")]
    [InlineData("tok_slow")]
    [InlineData("tok_timeout")]
    [InlineData("tok_error")]
    public async Task A_refund_succeeds_once_whatever_the_gateway_does(string token)
    {
        await StartWorkerAsync(token == "tok_slow" ? null : Fast);
        var paymentId = await CreateSucceededPaymentAsync(token);

        var (refundId, _) = await CreateRefundAsync(paymentId, 3_000);

        await WaitForRefundAsync(refundId, PaymentStatus.Succeeded);
        await AssertRefundedOnceAsync(paymentId, refundId);
    }

    [Fact]
    public async Task Success_stores_status_amounts_journal_event_and_inbox_together()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);

        await ProcessRefundAsync(BuildWorker(), messageId, refundId);

        var refund = await GetRefundAsync(refundId);
        Assert.Equal(PaymentStatus.Succeeded, refund.Status);
        Assert.StartsWith("re_", refund.GatewayReference);
        await AssertRefundedOnceAsync(paymentId, refundId);
        await using var context = CreateContext();
        Assert.Equal(1, await context.OutboxMessages.CountAsync(row => row.Type == "refund.succeeded", CancellationToken));
        Assert.Equal(1, await context.InboxMessages.CountAsync(row => row.Consumer == "refund", CancellationToken));
    }

    [Fact]
    public async Task A_declined_refund_releases_the_amount_without_a_journal()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        await RefundOutsideTheApiAsync(paymentId, 8_000);
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        var worker = BuildWorker();

        await ProcessRefundAsync(worker, messageId, refundId);
        await ProcessRefundAsync(worker, Guid.CreateVersion7(), refundId);

        var refund = await GetRefundAsync(refundId);
        Assert.Equal(PaymentStatus.Failed, refund.Status);
        Assert.Equal("amount_exceeds_charge", refund.FailureCode);
        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal((0, 0), (payment.RefundedAmount, payment.RefundReservedAmount));
        await using var context = CreateContext();
        Assert.Equal(1, await context.OutboxMessages.CountAsync(row => row.Type == "refund.failed", CancellationToken));
        Assert.False(await context.LedgerJournals.AnyAsync(row => row.SourceId == refundId, CancellationToken));
    }

    [Fact]
    public async Task The_same_message_processed_many_times_at_once_has_one_effect()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        var worker = BuildWorker();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ProcessRefundAsync(worker, messageId, refundId)));

        await AssertRefundedOnceAsync(paymentId, refundId);
    }

    [Fact]
    public async Task Several_refunds_of_one_payment_finish_at_the_same_time()
    {
        await StartWorkerAsync();
        var paymentId = await CreateSucceededPaymentAsync();

        var refunds = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            refunds.Add((await CreateRefundAsync(paymentId, 1_000)).RefundId);
        }

        foreach (var refundId in refunds)
        {
            await WaitForRefundAsync(refundId, PaymentStatus.Succeeded);
        }

        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal((10_000, 0), (payment.RefundedAmount, payment.RefundReservedAmount));
        // The platform keeps its fee of 400, so the merchant now owes it.
        Assert.Equal(-400, await GetMerchantBalanceAsync());
    }

    [Fact]
    public async Task Without_an_answer_the_amount_stays_reserved()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        Gateway.OnResponse = GatewayTraffic.ServerError;

        await ProcessRefundAsync(BuildWorker(), messageId, refundId);

        var refund = await GetRefundAsync(refundId);
        Assert.Equal(PaymentStatus.Processing, refund.Status);
        Assert.NotNull(refund.NextCheckAt);
        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal((0, 3_000), (payment.RefundedAmount, payment.RefundReservedAmount));
    }

    [Fact]
    public async Task Two_notifications_and_no_answer_still_make_one_journal()
    {
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri);
        await StartWorkerAsync();
        var paymentId = await CreateSucceededPaymentAsync("tok_duplicate_webhook");
        await WaitUntilAsync(() => Task.FromResult(NotificationsReceived == 2), "notifications of the charge");
        SendNotificationsTo(api);
        Gateway.OnResponse = GatewayTraffic.ServerError;

        var (refundId, _) = await CreateRefundAsync(paymentId, 3_000);

        await WaitForRefundAsync(refundId, PaymentStatus.Succeeded);
        await WaitUntilAsync(() => Task.FromResult(Notifications.Length == 2), "two notifications");
        Assert.Equal([204, 204], Notifications);
        await AssertRefundedOnceAsync(paymentId, refundId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refund_message_that_cannot_be_processed_is_set_aside(bool readable)
    {
        await StartWorkerAsync();
        var paymentId = await CreateSucceededPaymentAsync();
        var body = readable ? $$"""{"payment_id":"{{paymentId}}","refund_id":"{{Guid.NewGuid()}}"}""" : "{}";

        await PublishAsync(PaymentEvent.RefundCreatedType, Guid.NewGuid().ToString(), body);

        await WaitUntilAsync(
            async () => await CountMessagesAsync(Topology.RefundDeadLetterQueue) == 1, "dead letter");
        Assert.Equal(0u, await CountMessagesAsync(Topology.DeadLetterQueue));
        var (refundId, _) = await CreateRefundAsync(paymentId, 3_000);
        await WaitForRefundAsync(refundId, PaymentStatus.Succeeded);
    }

    [Fact]
    public async Task Refunds_of_another_provider_are_left_alone()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker(new Dictionary<string, string?> { ["Worker:FirstCheckDelay"] = "00:00:00" });
        await ProcessRefundAsync(worker, messageId, refundId);
        await using var context = CreateContext();
        await context.Database.ExecuteSqlAsync($"UPDATE payments SET provider = 'other'", CancellationToken);
        var requests = Gateway.Requests.Length;

        await worker.Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        Assert.Equal(requests, Gateway.Requests.Length);
    }

    [Fact]
    public async Task Payments_are_checked_even_when_refunds_cannot_be_read()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker(new Dictionary<string, string?> { ["Worker:FirstCheckDelay"] = "00:00:00" });
        await ProcessAsync(worker, messageId, paymentId);
        Gateway.OnResponse = null;
        await using var context = CreateContext();
        await context.Database.ExecuteSqlAsync($"ALTER TABLE refunds RENAME TO unavailable", CancellationToken);

        await worker.Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
    }

    [Fact]
    public async Task Sweeps_running_at_the_same_time_check_each_refund_once()
    {
        var paymentId = await CreateSucceededPaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker(new Dictionary<string, string?> { ["Worker:FirstCheckDelay"] = "00:00:00" });
        for (var i = 0; i < 5; i++)
        {
            var (refundId, messageId) = await CreateRefundAsync(paymentId, 1_000);
            await ProcessRefundAsync(worker, messageId, refundId);
        }

        Gateway.OnResponse = null;
        var before = Gateway.Requests.Length;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            BuildWorker().Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken)));

        Assert.Equal(before + 5, Gateway.Requests.Length);
        Assert.Equal(5_000, (await GetPaymentAsync(paymentId)).RefundedAmount);
    }
}
