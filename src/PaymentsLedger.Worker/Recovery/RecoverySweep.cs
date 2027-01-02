using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;
using PaymentsLedger.Worker.Processing;

namespace PaymentsLedger.Worker.Recovery;

/// <summary>
/// Resolves payments and refunds left in processing, for example after a timeout or a crash. It asks the gateway
/// about each one, waiting longer every time. Nothing is failed because of its age: only the gateway can decide.
/// </summary>
public sealed class RecoverySweep(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, WorkerOptions options, ILogger<RecoverySweep> logger)
    : BackgroundService
{
    // Small, so that a gateway that does not answer cannot hold a batch until its next check is due.
    private const int BatchSize = 10;
    private const int Concurrency = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SweepInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            while (await RunOnceAsync(stoppingToken))
            {
                // There may be more to check.
            }
        }
    }

    /// <summary>Checks one batch of the payments and one of the refunds that are due now.</summary>
    /// <returns>True if a batch was full, so there may be more.</returns>
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        // One after the other, so that a problem with refunds cannot hold back payments already claimed.
        var morePayments = await CheckBatchAsync(ClaimPaymentsAsync, cancellationToken);
        var moreRefunds = await CheckBatchAsync(ClaimRefundsAsync, cancellationToken);

        return morePayments || moreRefunds;
    }

    private async Task<bool> CheckBatchAsync(
        Func<CancellationToken, Task<List<GatewayRequest>>> claim, CancellationToken cancellationToken)
    {
        try
        {
            var requests = await claim(cancellationToken);
            await Parallel.ForEachAsync(
                requests,
                new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
                async (request, token) => await CheckAsync(request, token));

            return requests.Count == BatchSize;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "The recovery sweep failed and will run again");
            return false;
        }
    }

    // Only this gateway's operations: another one would not know them, and submitting them would charge twice.
    private Task<List<GatewayRequest>> ClaimPaymentsAsync(CancellationToken cancellationToken) => ClaimAsync(
        (context, now) => context.Payments.FromSql(
            $"""
            SELECT * FROM payments
            WHERE status = 'processing' AND next_check_at <= {now} AND provider = {FakeGatewayClient.Provider}
            ORDER BY next_check_at
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken),
        GatewayCharge.For, cancellationToken);

    private Task<List<GatewayRequest>> ClaimRefundsAsync(CancellationToken cancellationToken) => ClaimAsync(
        async (context, now) =>
        {
            var refunds = await context.Refunds.FromSql(
                $"""
                SELECT refunds.* FROM refunds
                JOIN payments ON payments.id = refunds.payment_id
                WHERE refunds.status = 'processing' AND refunds.next_check_at <= {now}
                    AND payments.provider = {FakeGatewayClient.Provider}
                ORDER BY refunds.next_check_at
                LIMIT {BatchSize}
                FOR UPDATE OF refunds SKIP LOCKED
                """).ToListAsync(cancellationToken);

            // Entity Framework connects each refund to its payment.
            var paymentIds = refunds.Select(refund => refund.PaymentId).ToArray();
            await context.Payments.Where(payment => paymentIds.Contains(payment.Id)).LoadAsync(cancellationToken);
            return refunds;
        },
        GatewayRefund.For, cancellationToken);

    // Scheduling the next check before asking the gateway keeps other workers away from the same rows,
    // and a crash after this point only delays the check.
    private async Task<List<GatewayRequest>> ClaimAsync<TOperation>(
        Func<PaymentsDbContext, DateTimeOffset, Task<List<TOperation>>> lockDue,
        Func<TOperation, GatewayRequest> toRequest, CancellationToken cancellationToken)
        where TOperation : GatewayOperation
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var operations = await lockDue(context, now);

        foreach (var operation in operations)
        {
            operation.ScheduleNextCheck(now, options.FirstCheckDelay, options.MaxCheckDelay);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return operations.ConvertAll(operation => toRequest(operation));
    }

    private async Task CheckAsync(GatewayRequest request, CancellationToken cancellationToken)
    {
        // The request that created the operation ended long ago, so this is a trace of its own.
        using var activity = Tracing.Source.StartActivity(
            request is GatewayRefund ? "check refund" : "check payment");
        activity?.SetTag(Tracing.OperationId, request.Reference.ToString());

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var result = await services.GetRequiredService<IPaymentGateway>().ResumeAsync(request, cancellationToken);

            await (request is GatewayRefund
                ? services.GetRequiredService<RefundResults>().RecordAsync(request.Reference, result, cancellationToken)
                : services.GetRequiredService<PaymentResults>().RecordAsync(request.Reference, result, cancellationToken));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            activity.SetError(exception);
            logger.LogError(exception, "{Reference} could not be checked", request.Reference);
        }
    }
}
