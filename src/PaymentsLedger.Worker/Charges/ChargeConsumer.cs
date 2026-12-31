using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Worker.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace PaymentsLedger.Worker.Charges;

public sealed class ChargeConsumer(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger<ChargeConsumer> logger)
    : RabbitMqService(connectionFactory, options, logger)
{
    private const ushort Concurrency = 10;

    private const int MaxFailures = 5;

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
            // Payments are stored before their event, so this message can never become valid.
            logger.LogError(exception, "Message {MessageId} is set aside", delivery.BasicProperties.MessageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
        }
        catch (Exception exception) when (!IsTemporary(exception) && GetFailures(delivery) >= MaxFailures - 1)
        {
            // Trying forever would keep a consumer slot busy, and enough of these messages would stop the queue.
            logger.LogError(
                exception, "Message {MessageId} is set aside after {Attempts} attempts",
                delivery.BasicProperties.MessageId, GetFailures(delivery) + 1);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
        }
        catch (Exception exception)
        {
            var delay = GetRetryDelay(GetFailures(delivery));
            logger.LogError(
                exception, "Message {MessageId} failed and returns to the queue in {Delay}",
                delivery.BasicProperties.MessageId, delay);

            await Task.Delay(delay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (channel.IsOpen && !cancellationToken.IsCancellationRequested)
            {
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, cancellationToken);
            }
        }
    }

    /// <summary>Infrastructure problems end on their own, so they are retried without a limit.</summary>
    private static bool IsTemporary(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            // Class 57 covers a server that is shutting down or starting, which Npgsql does not call transient.
            if (current is NpgsqlException { IsTransient: true } or TimeoutException or RabbitMQClientException
                || (current is PostgresException { SqlState: var state } && state.StartsWith("57", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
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

    // Which header counts returned messages depends on the RabbitMQ version. A new message has neither.
    private static int GetFailures(BasicDeliverEventArgs delivery)
    {
        var headers = delivery.BasicProperties.Headers;
        var count = headers?.TryGetValue("x-acquired-count", out var acquired) == true ? acquired
            : headers?.TryGetValue("x-delivery-count", out var delivered) == true ? delivered
            : 0;

        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    private TimeSpan GetRetryDelay(int failures)
    {
        var delay = Options.FirstRetryDelay * Math.Pow(2, Math.Min(failures, 10));

        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }

    private sealed record PaymentReference(
        [property: JsonPropertyName("payment_id")] Guid PaymentId);
}
