using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Worker.Charges;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>Calls the processor directly, to place failures at exact points.</summary>
public sealed class ChargeProcessorTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    [Fact]
    public async Task Approval_stores_status_journal_event_and_inbox_together()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();

        await ProcessAsync(BuildWorker(), messageId, paymentId);

        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.StartsWith("ch_", payment.GatewayReference);
        await AssertPostedOnceAsync(paymentId);
        Assert.Equal(["payment.created", "payment.succeeded"], await GetEventTypesAsync());
        Assert.Equal(1, await CountInboxAsync());
    }

    [Fact]
    public async Task A_decline_fails_the_payment_without_a_journal()
    {
        var (paymentId, messageId) = await CreatePaymentAsync("tok_unsupported");

        await ProcessAsync(BuildWorker(), messageId, paymentId);

        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("unsupported_token", payment.FailureCode);
        Assert.Equal(["payment.created", "payment.failed"], await GetEventTypesAsync());
        await using var context = CreateContext();
        Assert.Equal(0, await context.LedgerJournals.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task The_same_message_processed_many_times_at_once_has_one_effect()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        var worker = BuildWorker();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ProcessAsync(worker, messageId, paymentId)));
        await ProcessAsync(worker, messageId, paymentId);

        await AssertPostedOnceAsync(paymentId);
        Assert.Equal(["payment.created", "payment.succeeded"], await GetEventTypesAsync());
        Assert.Equal(1, await CountInboxAsync());
        Assert.Equal(new Dictionary<Guid, int> { [paymentId] = 1 }, await GetGatewayChargesAsync());
    }

    [Fact]
    public async Task A_second_message_for_a_finished_payment_has_no_effect()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        var worker = BuildWorker();
        await ProcessAsync(worker, messageId, paymentId);

        await ProcessAsync(worker, Guid.CreateVersion7(), paymentId);

        Assert.Equal(1, Gateway.Submissions);
        await AssertPostedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_crash_after_the_gateway_approved_is_resolved_by_looking_up()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        var worker = BuildWorker();
        Gateway.OnResponse = _ => throw new InvalidOperationException("Simulated crash.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(worker, messageId, paymentId));
        Assert.Equal(PaymentStatus.Processing, (await GetPaymentAsync(paymentId)).Status);
        Assert.Equal(0, await CountInboxAsync());

        Gateway.OnResponse = null;
        await ProcessAsync(worker, messageId, paymentId);

        Assert.Equal(["POST /charges", $"GET /charges/{paymentId}"], Gateway.Requests);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
        await AssertPostedOnceAsync(paymentId);
    }

    [Fact]
    public async Task A_crash_before_the_gateway_was_called_submits_after_looking_up()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        await using (var context = CreateContext())
        {
            var payment = await context.Payments.SingleAsync(CancellationToken);
            payment.StartProcessing(DateTimeOffset.UtcNow);
            await context.SaveChangesAsync(CancellationToken);
        }

        await ProcessAsync(BuildWorker(), messageId, paymentId);

        Assert.Equal([$"GET /charges/{paymentId}", "POST /charges"], Gateway.Requests);
        await AssertPostedOnceAsync(paymentId);
    }

    [Fact]
    public async Task Without_a_definite_answer_the_payment_stays_in_processing()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        Gateway.OnResponse = GatewayTraffic.ServerError;

        await ProcessAsync(BuildWorker(), messageId, paymentId);

        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.NotNull(payment.NextCheckAt);
        Assert.Equal(["payment.created"], await GetEventTypesAsync());
        Assert.Equal(1, await CountInboxAsync());
    }

    [Fact]
    public async Task An_approval_counts_even_if_another_delivery_finished_first_without_an_answer()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        var worker = BuildWorker();
        Gateway.OnResponse = async approval =>
        {
            Gateway.OnResponse = GatewayTraffic.ServerError;
            await ProcessAsync(worker, messageId, paymentId);
            return approval;
        };

        await ProcessAsync(worker, messageId, paymentId);

        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
        await AssertPostedOnceAsync(paymentId);
        Assert.Equal(1, await CountInboxAsync());
    }

    [Fact]
    public async Task A_failure_while_posting_leaves_no_partial_state()
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        await MakePostingFailAsync(paymentId);

        await Assert.ThrowsAsync<DbUpdateException>(() => ProcessAsync(BuildWorker(), messageId, paymentId));

        Assert.Equal(PaymentStatus.Processing, (await GetPaymentAsync(paymentId)).Status);
        Assert.Equal(["payment.created"], await GetEventTypesAsync());
        Assert.Equal(0, await CountInboxAsync());
    }

    private static async Task ProcessAsync(IHost worker, Guid messageId, Guid paymentId)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ChargeProcessor>()
            .ProcessAsync(messageId, paymentId, CancellationToken);
    }

    private async Task<string[]> GetEventTypesAsync()
    {
        await using var context = CreateContext();
        return await context.OutboxMessages.OrderBy(row => row.Type).Select(row => row.Type)
            .ToArrayAsync(CancellationToken);
    }

    private async Task<Dictionary<Guid, int>?> GetGatewayChargesAsync()
    {
        using var client = CreateGatewayClient();
        return await client.GetFromJsonAsync<Dictionary<Guid, int>>("/stats/charges", CancellationToken);
    }
}
