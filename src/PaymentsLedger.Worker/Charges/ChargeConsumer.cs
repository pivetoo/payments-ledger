using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Worker.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PaymentsLedger.Worker.Charges;

public sealed class ChargeConsumer(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger<ChargeConsumer> logger)
    : RabbitMqService(connectionFactory, options, logger)
{
    private const ushort Concurrency = 10;

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task RunAsync(IConnection connection, CancellationToken cancellationToken)
    {
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: Concurrency),
            cancellationToken);
        await Topology.DeclareAsync(channel, cancellationToken);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: Concurrency, global: false, cancellationToken);

        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, delivery, cancellationToken);
        channel.ChannelShutdownAsync += (_, _) => Stop();
        // Raised when the broker cancels the consumer, for example because the queue was deleted.
        consumer.UnregisteredAsync += (_, _) => Stop();

        await channel.BasicConsumeAsync(Topology.ChargeQueue, autoAck: false, consumer, cancellationToken);
        await stopped.Task.WaitAsync(cancellationToken);

        Task Stop()
        {
            stopped.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        try
        {
            if (!TryRead(delivery, out var messageId, out var paymentId))
            {
                logger.LogError("Message {MessageId} cannot be read", delivery.BasicProperties.MessageId);
                await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ChargeProcessor>()
                .ProcessAsync(messageId, paymentId, cancellationToken);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the channel returns the message to the queue.
        }
        catch (PaymentNotFoundException exception)
        {
            logger.LogError(exception, "Message {MessageId} is set aside", delivery.BasicProperties.MessageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
        }
        catch (Exception exception)
        {
            var delay = GetRetryDelay(delivery);
            logger.LogError(
                exception, "Message {MessageId} failed and returns to the queue in {Delay}",
                delivery.BasicProperties.MessageId, delay);

            await Task.Delay(delay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (channel.IsOpen)
            {
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, cancellationToken);
            }
        }
    }

    private static bool TryRead(BasicDeliverEventArgs delivery, out Guid messageId, out Guid paymentId)
    {
        paymentId = Guid.Empty;

        if (!Guid.TryParse(delivery.BasicProperties.MessageId, out messageId))
        {
            return false;
        }

        try
        {
            paymentId = JsonSerializer.Deserialize<PaymentReference>(delivery.Body.Span)?.PaymentId ?? Guid.Empty;
        }
        catch (JsonException)
        {
            return false;
        }

        return paymentId != Guid.Empty;
    }

    // Quorum queues count how many times a message has been returned.
    private static TimeSpan GetRetryDelay(BasicDeliverEventArgs delivery)
    {
        object? header = null;
        delivery.BasicProperties.Headers?.TryGetValue("x-delivery-count", out header);
        var attempts = Math.Min(Convert.ToInt32(header ?? 0, CultureInfo.InvariantCulture), 10);

        return TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempts), MaxRetryDelay.TotalSeconds));
    }

    private sealed record PaymentReference(
        [property: JsonPropertyName("payment_id")] Guid PaymentId);
}
