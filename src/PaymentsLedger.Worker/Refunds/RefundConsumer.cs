using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Worker.Processing;
using RabbitMQ.Client;

namespace PaymentsLedger.Worker.Refunds;

public sealed class RefundConsumer(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger<RefundConsumer> logger)
    : OperationConsumer<Refund, RefundProcessor>(Topology.RefundQueue, connectionFactory, scopeFactory, options, logger)
{
    protected override Guid? GetOperationId(PaymentEvent message) => message.RefundId;
}
