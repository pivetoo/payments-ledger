using RabbitMQ.Client;

namespace PaymentsLedger.Infrastructure.Messaging;

public static class Topology
{
    public const string Exchange = "payments.events";
    public const string ChargeQueue = "payments.charge";
    public const string DeadLetterQueue = "payments.charge.dead";

    public const string RefundQueue = "payments.refund";
    public const string RefundDeadLetterQueue = "payments.refund.dead";

    private const string DeadLetterExchange = "payments.dead";

    /// <summary>Events that must reach a queue. The others have no consumer yet and may be discarded.</summary>
    public static bool RequiresQueue(string eventType) =>
        eventType is PaymentEvent.CreatedType or PaymentEvent.RefundCreatedType;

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

        // A queue of their own, so that refunds and charges cannot hold each other up. The default exchange
        // delivers the messages set aside directly to the queue with that name.
        await DeclareQueueAsync(channel, RefundDeadLetterQueue, [], cancellationToken);
        await DeclareQueueAsync(
            channel, RefundQueue,
            new()
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = RefundDeadLetterQueue,
                ["x-delivery-limit"] = -1
            },
            cancellationToken);
        await channel.QueueBindAsync(
            RefundQueue, Exchange, PaymentEvent.RefundCreatedType, cancellationToken: cancellationToken);
    }

    private static Task DeclareQueueAsync(
        IChannel channel, string name, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        arguments["x-queue-type"] = "quorum";

        return channel.QueueDeclareAsync(
            name, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: cancellationToken);
    }
}
