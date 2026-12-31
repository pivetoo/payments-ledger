using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker.Processing;

namespace PaymentsLedger.Worker.Refunds;

public sealed class RefundProcessor(
    PaymentsDbContext context, RefundResults results, IPaymentGateway gateway, TimeProvider timeProvider,
    WorkerOptions options)
    : OperationProcessor<Refund>("refund", context, results, gateway, timeProvider, options);
