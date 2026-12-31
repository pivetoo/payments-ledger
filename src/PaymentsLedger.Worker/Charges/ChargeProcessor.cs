using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker.Processing;

namespace PaymentsLedger.Worker.Charges;

public sealed class ChargeProcessor(
    PaymentsDbContext context, PaymentResults results, IPaymentGateway gateway, TimeProvider timeProvider,
    WorkerOptions options)
    : OperationProcessor<Payment>("charge", context, results, gateway, timeProvider, options);
