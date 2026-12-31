using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Gateways;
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
    // Small, so that a gateway that does not answer cannot hold a batch until its next check is due.
    private const int BatchSize = 10;
    private const int Concurrency = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SweepInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (await RunOnceAsync(stoppingToken) == BatchSize)
                {
                    // A full batch means there may be more to check.
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The recovery sweep failed and will run again");
            }
        }
    }

    /// <summary>Checks one batch of the payments that are due now, and returns how many there were.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var charges = await ClaimAsync(cancellationToken);
        await Parallel.ForEachAsync(
            charges,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            async (charge, token) => await CheckAsync(charge, token));

        return charges.Count;
    }

    // Only this gateway's payments: another one would not know the charge, and submitting it would charge twice.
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
            WHERE status = 'processing' AND next_check_at <= {now} AND provider = {FakeGatewayClient.Provider}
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
