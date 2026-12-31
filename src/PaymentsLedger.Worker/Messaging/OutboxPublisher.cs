using System.Text;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using RabbitMQ.Client;

namespace PaymentsLedger.Worker.Messaging;

/// <summary>
/// Publishes stored events. A message is marked as published only after RabbitMQ confirms it, so a crash in
/// between publishes it again: consumers must expect repeated messages.
/// </summary>
public sealed class OutboxPublisher(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory, TimeProvider timeProvider,
    WorkerOptions options, ILogger<OutboxPublisher> logger)
    : RabbitMqService(connectionFactory, options, logger)
{
    private const int BatchSize = 50;

    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(10);

    protected override async Task RunAsync(IConnection connection, CancellationToken cancellationToken)
    {
        // With tracking enabled, publishing only completes when the broker has confirmed the message.
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        await Topology.DeclareAsync(channel, cancellationToken);

        while (true)
        {
            var published = await PublishBatchAsync(channel, cancellationToken);

            if (published < BatchSize)
            {
                await Task.Delay(Options.OutboxPollInterval, cancellationToken);
            }
        }
    }

    private async Task<int> PublishBatchAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // SKIP LOCKED lets several workers publish different messages at the same time.
        var messages = await context.OutboxMessages.FromSql(
            $"""
            SELECT * FROM outbox_messages
            WHERE published_at IS NULL
            ORDER BY id
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);

        try
        {
            foreach (var message in messages)
            {
                message.MarkAttempt();
                await PublishAsync(channel, message, cancellationToken);
                message.MarkPublished(timeProvider.GetUtcNow());
            }
        }
        finally
        {
            // Also after a failure or during shutdown, to keep what was already confirmed.
            await context.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }

        return messages.Count;
    }

    private static async Task PublishAsync(IChannel channel, OutboxMessage message, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConfirmTimeout);

        await channel.BasicPublishAsync(
            Topology.Exchange,
            routingKey: message.Type,
            mandatory: Topology.RequiresQueue(message.Type),
            new BasicProperties
            {
                MessageId = message.Id.ToString(),
                Type = message.Type,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent
            },
            Encoding.UTF8.GetBytes(message.Payload),
            timeout.Token);
    }
}
