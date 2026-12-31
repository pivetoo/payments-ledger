using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Worker.Recovery;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>Covers the gateway's failure tokens and the sweep that resolves payments left in processing.</summary>
public sealed class RecoveryTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    // The first check comes well after the timeout, as in production.
    private static readonly Dictionary<string, string?> Fast = new()
    {
        ["Worker:GatewayTimeout"] = "00:00:00.500",
        ["Worker:FirstCheckDelay"] = "00:00:02",
        ["Worker:SweepInterval"] = "00:00:00.100"
    };

    private static readonly Dictionary<string, string?> CheckImmediately = new()
    {
        ["Worker:FirstCheckDelay"] = "00:00:00"
    };

    [Fact]
    public async Task A_charge_that_never_answers_succeeds_with_one_charge_and_one_journal()
    {
        await StartWorkerAsync(Fast);

        var (paymentId, _) = await CreatePaymentAsync("tok_timeout");

        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        Assert.Equal(1, Gateway.Submissions);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_charge_that_never_answers_is_not_repeated_when_the_message_is_redelivered()
    {
        var (paymentId, messageId) = await CreatePaymentAsync("tok_timeout");
        var worker = BuildWorker(new Dictionary<string, string?> { ["Worker:GatewayTimeout"] = "00:00:01" });
        await ProcessAsync(worker, messageId, paymentId);
        Assert.Equal(PaymentStatus.Processing, (await GetPaymentAsync(paymentId)).Status);

        await ProcessAsync(worker, Guid.CreateVersion7(), paymentId);

        Assert.Equal(1, Gateway.Submissions);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_slow_charge_succeeds()
    {
        await StartWorkerAsync();

        var (paymentId, _) = await CreatePaymentAsync("tok_slow");

        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_gateway_error_is_submitted_again_until_it_succeeds()
    {
        await StartWorkerAsync(Fast);

        var (paymentId, _) = await CreatePaymentAsync("tok_error");

        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        Assert.Equal(3, Gateway.Submissions);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_declined_charge_fails_without_a_journal()
    {
        await StartWorkerAsync();

        var (paymentId, _) = await CreatePaymentAsync("tok_declined");

        await WaitForStatusAsync(paymentId, PaymentStatus.Failed);
        Assert.Equal("card_declined", (await GetPaymentAsync(paymentId)).FailureCode);
        await using var context = CreateContext();
        Assert.Equal(0, await context.LedgerJournals.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Without_an_answer_the_payment_waits_longer_and_is_never_failed()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        await ProcessAsync(BuildWorker(CheckImmediately), messageId, paymentId);
        var requests = Gateway.Requests.Length;

        // The default settings apply here: the second check comes two minutes after the first one.
        var sweep = BuildWorker().Services.GetRequiredService<RecoverySweep>();
        await sweep.RunOnceAsync(CancellationToken);
        await sweep.RunOnceAsync(CancellationToken);

        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.InRange(
            payment.NextCheckAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(120));
        Assert.Equal(requests + 1, Gateway.Requests.Length);
        Assert.Equal(1, Gateway.Submissions);
    }

    [Fact]
    public async Task Sweeps_running_at_the_same_time_check_each_payment_once()
    {
        for (var i = 0; i < 10; i++)
        {
            var (paymentId, messageId) = await CreatePaymentAsync();
            Gateway.OnResponse = GatewayTraffic.ServerError;
            await ProcessAsync(BuildWorker(CheckImmediately), messageId, paymentId);
        }

        Gateway.OnResponse = null;
        var before = Gateway.Requests.Length;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            BuildWorker().Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken)));

        Assert.Equal(before + 10, Gateway.Requests.Length);
        await using var context = CreateContext();
        Assert.Equal(10, await context.Payments.CountAsync(
            payment => payment.Status == PaymentStatus.Succeeded, CancellationToken));
    }

    [Fact]
    public async Task One_payment_that_cannot_be_recorded_does_not_stop_the_others()
    {
        var broken = await CreatePaymentAsync();
        var healthy = await CreatePaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker(CheckImmediately);
        await ProcessAsync(worker, broken.MessageId, broken.PaymentId);
        await ProcessAsync(worker, healthy.MessageId, healthy.PaymentId);
        Gateway.OnResponse = null;
        await MakePostingFailAsync(broken.PaymentId);

        await worker.Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        Assert.Equal(PaymentStatus.Processing, (await GetPaymentAsync(broken.PaymentId)).Status);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(healthy.PaymentId)).Status);
    }

    [Fact]
    public async Task Two_notifications_and_no_answer_still_make_one_journal()
    {
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri);
        SendNotificationsTo(api);
        Gateway.OnResponse = GatewayTraffic.ServerError;
        await StartWorkerAsync();

        var (paymentId, _) = await CreatePaymentAsync("tok_duplicate_webhook");

        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        await WaitUntilAsync(() => Task.FromResult(Notifications.Length == 2), "two notifications");
        Assert.Equal([204, 204], Notifications);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_notification_that_times_out_is_sent_again()
    {
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri);
        SendNotificationsTo(api, firstTimesOut: true);
        Gateway.OnResponse = GatewayTraffic.ServerError;
        await StartWorkerAsync();

        var (paymentId, _) = await CreatePaymentAsync();

        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        await AssertChargedOnceAsync(paymentId);
    }

    [Fact]
    public async Task Payments_of_another_provider_are_left_alone()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;
        var worker = BuildWorker(CheckImmediately);
        await ProcessAsync(worker, messageId, paymentId);
        await using var context = CreateContext();
        await context.Database.ExecuteSqlAsync($"UPDATE payments SET provider = 'other'", CancellationToken);
        var requests = Gateway.Requests.Length;

        await worker.Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        Assert.Equal(requests, Gateway.Requests.Length);
    }

    private async Task AssertChargedOnceAsync(Guid paymentId)
    {
        Assert.Equal(new Dictionary<Guid, int> { [paymentId] = 1 }, await GetGatewayChargesAsync());
        await AssertPostedOnceAsync(paymentId);
    }
}
