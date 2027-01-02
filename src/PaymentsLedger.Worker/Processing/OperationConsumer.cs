using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Telemetry;
using PaymentsLedger.Worker.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace PaymentsLedger.Worker.Processing;

/// <summary>Handles an event about a payment or refund. The same message may arrive more than once.</summary>
public interface IOperationProcessor
{
    Task ProcessAsync(Guid messageId, Guid operationId, CancellationToken cancellationToken);
}

/// <summary>Reads the messages of one queue and gives each one to a processor.</summary>
public abstract class OperationConsumer<TProcessor>(
    string queue, IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger logger)
    : RabbitMqService(connectionFactory, options, logger)
    where TProcessor : IOperationProcessor
{
    /// <returns>The payment or refund the message is about, or null if it does not say.</returns>
    protected abstract Guid? GetOperationId(PaymentEvent message);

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

        await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken);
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
            if (!TryRead(delivery, out var messageId, out var operationId))
            {
                Logger.LogError("Message {MessageId} cannot be read", delivery.BasicProperties.MessageId);
                await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
                return;
            }

            await ProcessAsync(delivery, messageId, operationId, cancellationToken);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the channel returns the message to the queue.
        }
        catch (OperationNotFoundException exception)
        {
            // Payments and refunds are stored before their event, so this message can never become valid.
            Logger.LogError(exception, "Message {MessageId} is set aside", delivery.BasicProperties.MessageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
        }
        catch (Exception exception) when (!IsTemporary(exception) && GetFailures(delivery) >= MaxFailures - 1)
        {
            // Trying forever would keep a consumer slot busy, and enough of these messages would stop the queue.
            Logger.LogError(
                exception, "Message {MessageId} is set aside after {Attempts} attempts",
                delivery.BasicProperties.MessageId, GetFailures(delivery) + 1);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken);
        }
        catch (Exception exception)
        {
            var delay = GetRetryDelay(GetFailures(delivery));
            Logger.LogError(
                exception, "Message {MessageId} failed and returns to the queue in {Delay}",
                delivery.BasicProperties.MessageId, delay);

            await Task.Delay(delay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (channel.IsOpen && !cancellationToken.IsCancellationRequested)
            {
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, cancellationToken);
            }
        }
    }

    private async Task ProcessAsync(
        BasicDeliverEventArgs delivery, Guid messageId, Guid operationId, CancellationToken cancellationToken)
    {
        var traceParent = delivery.BasicProperties.Headers?.TryGetValue(Tracing.ParentHeader, out var header) == true
            && header is byte[] bytes ? Encoding.ASCII.GetString(bytes) : null;

        using var activity = Tracing.Source.StartActivity(
            $"process {queue}", ActivityKind.Consumer, Tracing.Parse(traceParent));
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination.name", queue);
        activity?.SetTag("messaging.message.id", messageId.ToString());
        activity?.SetTag(Tracing.OperationId, operationId.ToString());

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TProcessor>()
                .ProcessAsync(messageId, operationId, cancellationToken);
        }
        catch (Exception exception)
        {
            activity.SetError(exception);
            throw;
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

    private bool TryRead(BasicDeliverEventArgs delivery, out Guid messageId, out Guid operationId)
    {
        operationId = Guid.Empty;

        if (!Guid.TryParse(delivery.BasicProperties.MessageId, out messageId))
        {
            return false;
        }

        try
        {
            var message = JsonSerializer.Deserialize<PaymentEvent>(delivery.Body.Span);
            operationId = message is null ? Guid.Empty : GetOperationId(message) ?? Guid.Empty;
        }
        catch (JsonException)
        {
            return false;
        }

        return operationId != Guid.Empty;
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
}
