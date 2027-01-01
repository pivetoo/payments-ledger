using RabbitMQ.Client;

namespace PaymentsLedger.Infrastructure.Messaging;

public static class Topology
{
    public const string Exchange = "payments.events";
    public const string ChargeQueue = "payments.charge";
    public const string DeadLetterQueue = "payments.charge.dead";

    public const string RefundQueue = "payments.refund";
    public const string RefundDeadLetterQueue = "payments.refund.dead";

    public const string WebhookQueue = "payments.webhook";
    public const string WebhookDeadLetterQueue = "payments.webhook.dead";

    private const string DeadLetterExchange = "payments.dead";

    /// <summary>Safe to run many times. Publisher and consumer both call it, so either can start first.</summary>
    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(
            Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(
            DeadLetterExchange, ExchangeType.Fanout, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);

        await DeclareQueueAsync(channel, DeadLetterQueue, [], cancellationToken);
        await channel.QueueBindAsync(
            DeadLetterQueue, DeadLetterExchange, routingKey: "", cancellationToken: cancellationToken);

        // RabbitMQ gives up after 20 deliveries by default. The consumers decide instead, because a long database
        // outage must not lose charges or refunds.
        await DeclareQueueAsync(
            channel, ChargeQueue,
            new() { ["x-dead-letter-exchange"] = DeadLetterExchange, ["x-delivery-limit"] = -1 }, cancellationToken);
        await channel.QueueBindAsync(
            ChargeQueue, Exchange, PaymentEvent.CreatedType, cancellationToken: cancellationToken);

        // Queues of their own, so that charges, refunds and webhooks cannot hold each other up.
        await DeclareWithDeadLetterAsync(
            channel, RefundQueue, RefundDeadLetterQueue, [PaymentEvent.RefundCreatedType], cancellationToken);
        await DeclareWithDeadLetterAsync(
            channel, WebhookQueue, WebhookDeadLetterQueue,
            [
                PaymentEvent.SucceededType, PaymentEvent.FailedType,
                PaymentEvent.RefundSucceededType, PaymentEvent.RefundFailedType
            ],
            cancellationToken);
    }

    private static async Task DeclareWithDeadLetterAsync(
        IChannel channel, string queue, string deadLetterQueue, string[] eventTypes,
        CancellationToken cancellationToken)
    {
        await DeclareQueueAsync(channel, deadLetterQueue, [], cancellationToken);
        await DeclareQueueAsync(
            channel, queue,
            new()
            {
                // The default exchange delivers directly to the queue with that name.
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = deadLetterQueue,
                ["x-delivery-limit"] = -1
            },
            cancellationToken);

        foreach (var eventType in eventTypes)
        {
            await channel.QueueBindAsync(queue, Exchange, eventType, cancellationToken: cancellationToken);
        }
    }

    private static Task DeclareQueueAsync(
        IChannel channel, string name, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        arguments["x-queue-type"] = "quorum";

        return channel.QueueDeclareAsync(
            name, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: cancellationToken);
    }
}
