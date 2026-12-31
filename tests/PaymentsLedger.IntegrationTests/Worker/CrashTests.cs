using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker.Recovery;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>Stops the worker at every step of a charge and finishes the payment with another worker.</summary>
public sealed class CrashTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    public enum Step
    {
        BeforeProcessingIsSaved,
        AfterProcessingIsSaved,
        BeforeTheGatewayIsCalled,
        AfterTheGatewayAnswered,
        BeforeTheResultIsSaved,
        AfterTheResultIsSaved
    }

    private static readonly Dictionary<string, string?> CheckImmediately = new()
    {
        ["Worker:FirstCheckDelay"] = "00:00:00"
    };

    [Theory]
    [InlineData(Step.BeforeProcessingIsSaved)]
    [InlineData(Step.AfterProcessingIsSaved)]
    [InlineData(Step.BeforeTheGatewayIsCalled)]
    [InlineData(Step.AfterTheGatewayAnswered)]
    [InlineData(Step.BeforeTheResultIsSaved)]
    [InlineData(Step.AfterTheResultIsSaved)]
    public async Task Redelivery_finishes_the_payment(Step step)
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        await CrashAsync(step, messageId, paymentId);

        await ProcessAsync(BuildWorker(), messageId, paymentId);

        await AssertChargedOnceAsync(paymentId);
    }

    [Theory]
    [InlineData(Step.AfterProcessingIsSaved)]
    [InlineData(Step.BeforeTheGatewayIsCalled)]
    [InlineData(Step.AfterTheGatewayAnswered)]
    [InlineData(Step.BeforeTheResultIsSaved)]
    public async Task The_sweep_finishes_the_payment_when_the_message_is_gone(Step step)
    {
        var (paymentId, messageId) = await CreatePaymentAsync();
        await CrashAsync(step, messageId, paymentId);
        Assert.Equal(PaymentStatus.Processing, (await GetPaymentAsync(paymentId)).Status);

        await BuildWorker().Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        await AssertChargedOnceAsync(paymentId);
    }

    [Theory]
    [InlineData(Step.BeforeProcessingIsSaved)]
    [InlineData(Step.AfterProcessingIsSaved)]
    [InlineData(Step.BeforeTheGatewayIsCalled)]
    [InlineData(Step.AfterTheGatewayAnswered)]
    [InlineData(Step.BeforeTheResultIsSaved)]
    [InlineData(Step.AfterTheResultIsSaved)]
    public async Task Redelivery_finishes_the_refund(Step step)
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        await CrashAsync(step, worker => ProcessRefundAsync(worker, messageId, refundId));

        await ProcessRefundAsync(BuildWorker(), messageId, refundId);

        await AssertRefundedOnceAsync(paymentId, refundId);
    }

    [Theory]
    [InlineData(Step.AfterProcessingIsSaved)]
    [InlineData(Step.BeforeTheGatewayIsCalled)]
    [InlineData(Step.AfterTheGatewayAnswered)]
    [InlineData(Step.BeforeTheResultIsSaved)]
    public async Task The_sweep_finishes_the_refund_when_the_message_is_gone(Step step)
    {
        var paymentId = await CreateSucceededPaymentAsync();
        var (refundId, messageId) = await CreateRefundAsync(paymentId, 3_000);
        await CrashAsync(step, worker => ProcessRefundAsync(worker, messageId, refundId));

        await BuildWorker().Services.GetRequiredService<RecoverySweep>().RunOnceAsync(CancellationToken);

        await AssertRefundedOnceAsync(paymentId, refundId);
    }

    private Task CrashAsync(Step step, Guid messageId, Guid paymentId) =>
        CrashAsync(step, worker => ProcessAsync(worker, messageId, paymentId));

    private async Task CrashAsync(Step step, Func<IHost, Task> process)
    {
        var worker = BuildWorker(CheckImmediately, services => services.ConfigureDbContext<PaymentsDbContext>(
            options => options.AddInterceptors(new CrashOnCommit(step))));
        Gateway.OnRequest = () => CrashIf(step == Step.BeforeTheGatewayIsCalled);
        Gateway.OnResponse = response =>
        {
            CrashIf(step == Step.AfterTheGatewayAnswered);
            return Task.FromResult(response);
        };

        await Assert.ThrowsAsync<SimulatedCrashException>(() => process(worker));

        Gateway.OnRequest = null;
        Gateway.OnResponse = null;
    }

    private async Task AssertChargedOnceAsync(Guid paymentId)
    {
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
        Assert.Equal(new Dictionary<Guid, int> { [paymentId] = 1 }, await GetGatewayChargesAsync());
        await AssertPostedOnceAsync(paymentId);
    }

    private static void CrashIf(bool condition)
    {
        if (condition)
        {
            throw new SimulatedCrashException();
        }
    }

    private sealed class SimulatedCrashException : Exception;

    /// <summary>The first commit saves the processing status and the second one saves the result.</summary>
    private sealed class CrashOnCommit(Step step) : DbTransactionInterceptor
    {
        private int _commits;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            _commits++;
            CrashIf(step == (_commits == 1 ? Step.BeforeProcessingIsSaved : Step.BeforeTheResultIsSaved));
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            CrashIf(step == (_commits == 1 ? Step.AfterProcessingIsSaved : Step.AfterTheResultIsSaved));
            return Task.CompletedTask;
        }
    }
}
