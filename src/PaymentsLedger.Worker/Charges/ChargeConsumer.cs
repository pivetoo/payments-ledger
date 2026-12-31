using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Worker.Processing;
using RabbitMQ.Client;

namespace PaymentsLedger.Worker.Charges;

public sealed class ChargeConsumer(
    IConnectionFactory connectionFactory, IServiceScopeFactory scopeFactory,
    WorkerOptions options, ILogger<ChargeConsumer> logger)
    : OperationConsumer<Payment, ChargeProcessor>(Topology.ChargeQueue, connectionFactory, scopeFactory, options, logger)
{
    protected override Guid? GetOperationId(PaymentEvent message) => message.PaymentId;
}
