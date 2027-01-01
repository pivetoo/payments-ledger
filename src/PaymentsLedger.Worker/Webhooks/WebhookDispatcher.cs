using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Worker.Webhooks;

/// <summary>
/// Sends the deliveries that are due. A merchant may receive an event twice, for example if the worker stops
/// after the merchant accepted it, but never loses one.
/// </summary>
public sealed class WebhookDispatcher(
    IServiceScopeFactory scopeFactory, WebhookSender sender, TimeProvider timeProvider, WorkerOptions options,
    ILogger<WebhookDispatcher> logger)
    : BackgroundService
{
    private const int MaxInFlight = 50;
    private const int MaxInFlightPerEndpoint = 5;

    /// <summary>Added to the timeout, so that a claim does not end while its worker is still sending.</summary>
    private static readonly TimeSpan ClaimMargin = TimeSpan.FromSeconds(50);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // By endpoint. One that is still busy gets nothing more, so a slow merchant only delays itself.
        var sending = new Dictionary<Guid, (int Count, Task Task)>();

        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var endpointId in sending.Where(pair => pair.Value.Task.IsCompleted).Select(pair => pair.Key).ToArray())
            {
                sending.Remove(endpointId);
            }

            var claimed = await TryClaimAsync(
                [.. sending.Keys], MaxInFlight - sending.Values.Sum(entry => entry.Count), stoppingToken);

            foreach (var group in claimed.GroupBy(delivery => delivery.EndpointId))
            {
                sending[group.Key] = (group.Count(), DeliverAllAsync(group, stoppingToken));
            }

            if (claimed.Count == 0)
            {
                await Task.WhenAny(
                    [.. sending.Values.Select(entry => entry.Task), Task.Delay(options.WebhookPollInterval, stoppingToken)]);
            }
        }

        await Task.WhenAll(sending.Values.Select(entry => entry.Task));
    }

    /// <summary>Claims once, then sends what it claimed and waits for the results.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken) =>
        await DeliverAllAsync(await ClaimAsync([], MaxInFlight, cancellationToken), cancellationToken);

    private async Task<List<WebhookDelivery>> TryClaimAsync(
        Guid[] busyEndpoints, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return limit > 0 ? await ClaimAsync(busyEndpoints, limit, cancellationToken) : [];
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Webhook deliveries could not be claimed");
            return [];
        }
    }

    // The claim is committed before anything is sent. If this worker stops, the claim ends and another one sends.
    private async Task<List<WebhookDelivery>> ClaimAsync(
        Guid[] busyEndpoints, int limit, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        var deliveries = await context.WebhookDeliveries.FromSql(
            $"""
            SELECT due.* FROM webhook_endpoints
            CROSS JOIN LATERAL (
                SELECT *, xmin FROM webhook_deliveries
                WHERE endpoint_id = webhook_endpoints.id AND status = 'pending' AND next_attempt_at <= {now}
                ORDER BY next_attempt_at
                LIMIT {MaxInFlightPerEndpoint}
                FOR UPDATE SKIP LOCKED) AS due
            WHERE webhook_endpoints.active AND webhook_endpoints.id <> ALL({busyEndpoints})
            ORDER BY due.next_attempt_at
            LIMIT {limit}
            """).ToListAsync(cancellationToken);

        // Entity Framework connects each delivery to its endpoint.
        var endpointIds = deliveries.Select(delivery => delivery.EndpointId).Distinct().ToArray();
        await context.WebhookEndpoints.Where(endpoint => endpointIds.Contains(endpoint.Id)).LoadAsync(cancellationToken);

        foreach (var delivery in deliveries)
        {
            delivery.Claim(until: now + options.WebhookTimeout + ClaimMargin);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return deliveries;
    }

    private Task DeliverAllAsync(IEnumerable<WebhookDelivery> deliveries, CancellationToken cancellationToken) =>
        Task.WhenAll(deliveries.Select(delivery => DeliverAsync(delivery, cancellationToken)));

    private async Task DeliverAsync(WebhookDelivery delivery, CancellationToken cancellationToken)
    {
        try
        {
            var responseCode = await sender.SendAsync(delivery, cancellationToken);

            await using var scope = scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            context.Attach(delivery);
            delivery.RecordAttempt(responseCode, timeProvider.GetUtcNow(), Random.Shared.NextDouble());

            // Saved even during shutdown: the merchant has already answered.
            await context.SaveChangesAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Sent again when the claim ends.
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Delivery {DeliveryId} was taken over by another attempt", delivery.Id);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Delivery {DeliveryId} failed and will be sent again", delivery.Id);
        }
    }
}
