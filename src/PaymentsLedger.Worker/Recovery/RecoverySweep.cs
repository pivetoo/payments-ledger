using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker.Charges;

namespace PaymentsLedger.Worker.Recovery;

/// <summary>
/// Resolves payments left in processing, for example after a timeout or a crash. It asks the gateway about each
/// one, waiting longer every time. A payment is never failed because of its age: only the gateway can decide that.
/// </summary>
public sealed class RecoverySweep(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, WorkerOptions options, ILogger<RecoverySweep> logger)
    : BackgroundService
{
    private const int BatchSize = 50;
    private const int Concurrency = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SweepInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The recovery sweep failed and will run again");
            }
        }
    }

    /// <summary>Checks the payments that are due now.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken) =>
        await Parallel.ForEachAsync(
            await ClaimAsync(cancellationToken),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            async (charge, token) => await CheckAsync(charge, token));

    // Scheduling the next check before asking the gateway keeps other workers away from the same payments,
    // and a crash after this point only delays the check.
    private async Task<List<GatewayCharge>> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        var payments = await context.Payments.FromSql(
            $"""
            SELECT * FROM payments
            WHERE status = 'processing' AND next_check_at <= {now}
            ORDER BY next_check_at
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        foreach (var payment in payments)
        {
            payment.ScheduleNextCheck(now, options.FirstCheckDelay, options.MaxCheckDelay);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return payments.ConvertAll(GatewayCharge.For);
    }

    private async Task CheckAsync(GatewayCharge charge, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IPaymentGateway>()
                .ResumeChargeAsync(charge, cancellationToken);
            await scope.ServiceProvider.GetRequiredService<PaymentResults>()
                .RecordAsync(charge.Reference, result, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Payment {PaymentId} could not be checked", charge.Reference);
        }
    }
}
