using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Worker.Maintenance;

/// <summary>Deletes expired idempotency keys, which would otherwise pile up forever.</summary>
public sealed class IdempotencyKeyCleanup(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, WorkerOptions options,
    ILogger<IdempotencyKeyCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.KeyCleanupInterval);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var now = timeProvider.GetUtcNow();
                var deleted = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>()
                    .IdempotencyRecords.Where(record => record.ExpiresAt <= now)
                    .ExecuteDeleteAsync(stoppingToken);

                logger.LogInformation("Deleted {Count} expired idempotency keys", deleted);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not delete expired idempotency keys");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
