using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;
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
        // Continues the trace of the request, or of whatever else caused the event.
        using var activity = Tracing.Source.StartActivity(
            $"publish {message.Type}", ActivityKind.Producer, Tracing.Parse(message.TraceContext));
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination.name", Topology.Exchange);
        activity?.SetTag("messaging.message.id", message.Id.ToString());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConfirmTimeout);

        var properties = new BasicProperties
        {
            MessageId = message.Id.ToString(),
            Type = message.Type,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent
        };

        // Without a span of its own, the message still carries the stored context.
        if ((activity?.Id ?? message.TraceContext) is { } traceParent)
        {
            properties.Headers = new Dictionary<string, object?> { [Tracing.ParentHeader] = traceParent };
        }

        try
        {
            await channel.BasicPublishAsync(
                Topology.Exchange, routingKey: message.Type, mandatory: true, properties,
                Encoding.UTF8.GetBytes(message.Payload), timeout.Token);
        }
        catch (Exception exception)
        {
            activity.SetError(exception);
            throw;
        }
    }
}
