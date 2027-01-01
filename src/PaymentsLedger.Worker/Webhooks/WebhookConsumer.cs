using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Worker.Processing;
using RabbitMQ.Client;

namespace PaymentsLedger.Worker.Webhooks;

public sealed class WebhookConsumer(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger<WebhookConsumer> logger)
    : OperationConsumer<WebhookPlanner>(Topology.WebhookQueue, connectionFactory, scopeFactory, options, logger)
{
    protected override Guid? GetOperationId(PaymentEvent message) => message.RefundId ?? message.PaymentId;
}
