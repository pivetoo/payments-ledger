using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Worker.Webhooks;

/// <summary>
/// Sends the deliveries that are due. A merchant may receive an event twice, for example if the worker stops
/// after the merchant accepted it, but never loses one.
/// </summary>
public sealed class WebhookDispatcher(
    IServiceScopeFactory scopeFactory, WebhookSender sender, TimeProvider timeProvider, WorkerOptions options,
    PaymentMetrics metrics, ILogger<WebhookDispatcher> logger)
    : BackgroundService
{
    private const int MaxInFlight = 200;

    // A merchant gets more while it has at most this many in flight, so it never has more than twice as many.
    private const int MaxClaimedPerMerchant = 5;

    /// <summary>Added to the timeout, so that a claim does not end while its worker is still sending.</summary>
    private static readonly TimeSpan ClaimMargin = TimeSpan.FromSeconds(50);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // By endpoint. One that is still busy gets nothing more, so that the merchant's other endpoints can go on.
        var sending = new Dictionary<Guid, (Guid MerchantId, int Count, Task Task)>();

        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var endpointId in sending.Where(pair => pair.Value.Task.IsCompleted).Select(pair => pair.Key).ToArray())
            {
                sending.Remove(endpointId);
            }

            // A merchant with many slow endpoints must not use up the capacity of everyone else.
            var busyMerchants = sending.Values.GroupBy(entry => entry.MerchantId)
                .Where(group => group.Sum(entry => entry.Count) > MaxClaimedPerMerchant)
                .Select(group => group.Key).ToArray();

            var claimed = await TryClaimAsync(
                busyMerchants, [.. sending.Keys], MaxInFlight - sending.Values.Sum(entry => entry.Count), stoppingToken);

            foreach (var group in claimed.GroupBy(delivery => delivery.EndpointId))
            {
                sending[group.Key] = (group.First().Endpoint.MerchantId, group.Count(), DeliverAllAsync(group, stoppingToken));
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
        await DeliverAllAsync(await ClaimAsync([], [], MaxInFlight, cancellationToken), cancellationToken);

    private async Task<List<WebhookDelivery>> TryClaimAsync(
        Guid[] busyMerchants, Guid[] busyEndpoints, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return limit > 0 ? await ClaimAsync(busyMerchants, busyEndpoints, limit, cancellationToken) : [];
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
        Guid[] busyMerchants, Guid[] busyEndpoints, int limit, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        var deliveries = await context.WebhookDeliveries.FromSql(
            $"""
            SELECT due.* FROM merchants
            CROSS JOIN LATERAL (
                SELECT delivery.*, delivery.xmin
                FROM webhook_deliveries AS delivery
                JOIN webhook_endpoints AS endpoint ON endpoint.id = delivery.endpoint_id
                WHERE endpoint.merchant_id = merchants.id AND endpoint.active AND endpoint.id <> ALL({busyEndpoints})
                    AND delivery.status = 'pending' AND delivery.next_attempt_at <= {now}
                ORDER BY delivery.next_attempt_at
                LIMIT {MaxClaimedPerMerchant}
                FOR UPDATE OF delivery SKIP LOCKED) AS due
            WHERE merchants.id <> ALL({busyMerchants})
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
            metrics.CountWebhookAttempt(delivery.Status);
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
