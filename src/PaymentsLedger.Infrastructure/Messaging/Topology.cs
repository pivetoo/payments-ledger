using RabbitMQ.Client;

namespace PaymentsLedger.Infrastructure.Messaging;

public static class Topology
{
    public const string Exchange = "payments.events";
    public const string ChargeQueue = "payments.charge";
    public const string DeadLetterQueue = "payments.charge.dead";

    private const string DeadLetterExchange = "payments.dead";

    /// <summary>Events that must reach a queue. The others have no consumer yet and may be discarded.</summary>
    public static bool RequiresQueue(string eventType) => eventType == PaymentEvent.CreatedType;

    /// <summary>Safe to run many times. Publisher and consumer both call it, so either can start first.</summary>
    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(
            Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(
            DeadLetterExchange, ExchangeType.Fanout, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            DeadLetterQueue, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(
            DeadLetterQueue, DeadLetterExchange, routingKey: "", cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            ChargeQueue, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                // RabbitMQ gives up after 20 deliveries by default. The consumer decides instead,
                // because a long database outage must not lose charges.
                ["x-delivery-limit"] = -1
            },
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(
            ChargeQueue, Exchange, PaymentEvent.CreatedType, cancellationToken: cancellationToken);
    }
}
