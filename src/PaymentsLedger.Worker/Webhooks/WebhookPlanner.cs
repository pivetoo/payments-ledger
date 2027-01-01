using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker.Processing;

namespace PaymentsLedger.Worker.Webhooks;

/// <summary>Turns an event into one delivery for each active endpoint of the merchant.</summary>
public sealed class WebhookPlanner(PaymentsDbContext context, TimeProvider timeProvider) : IOperationProcessor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private sealed record Body(Guid Id, string Type, DateTimeOffset CreatedAt, object Data);

    private sealed record PaymentData(Guid Id, string Status, long Amount, string Currency, string Reference);

    private sealed record RefundData(Guid Id, Guid PaymentId, string Status, long Amount, string Currency);

    public async Task ProcessAsync(Guid messageId, Guid operationId, CancellationToken cancellationToken)
    {
        // The message id is the id of the stored event.
        var message = await context.OutboxMessages.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == messageId, cancellationToken)
            ?? throw new OperationNotFoundException("Event", messageId);
        var (merchantId, data) = message.Type is PaymentEvent.RefundSucceededType or PaymentEvent.RefundFailedType
            ? await DescribeRefundAsync(operationId, cancellationToken)
            : await DescribePaymentAsync(operationId, cancellationToken);

        var endpointIds = await context.WebhookEndpoints
            .Where(endpoint => endpoint.MerchantId == merchantId && endpoint.Active)
            .Select(endpoint => endpoint.Id)
            .ToListAsync(cancellationToken);
        var payload = JsonSerializer.Serialize(
            new Body(message.Id, message.Type, message.CreatedAt, data), JsonOptions);

        // Each row is complete on its own. If the worker stops halfway, the message returns and adds the others.
        foreach (var endpointId in endpointIds)
        {
            var delivery = WebhookDelivery.Create(
                endpointId, message.Id, message.Type, payload, timeProvider.GetUtcNow());
            await context.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO webhook_deliveries
                    (id, endpoint_id, event_id, event_type, payload, status, attempts, next_attempt_at, manual_retry,
                     created_at)
                VALUES
                    ({delivery.Id}, {endpointId}, {delivery.EventId}, {delivery.EventType}, {delivery.Payload},
                     {EnumText<DeliveryStatus>.ToText(delivery.Status)}, {delivery.Attempts}, {delivery.NextAttemptAt},
                     {delivery.ManualRetry}, {delivery.CreatedAt})
                ON CONFLICT (endpoint_id, event_id) DO NOTHING
                """, cancellationToken);
        }
    }

    private async Task<(Guid MerchantId, object Data)> DescribePaymentAsync(
        Guid id, CancellationToken cancellationToken)
    {
        var payment = await context.Payments.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            ?? throw new OperationNotFoundException("Payment", id);

        return (payment.MerchantId, new PaymentData(
            payment.Id, EnumText<PaymentStatus>.ToText(payment.Status), payment.Amount,
            EnumText<Currency>.ToText(payment.Currency), payment.Reference));
    }

    private async Task<(Guid MerchantId, object Data)> DescribeRefundAsync(Guid id, CancellationToken cancellationToken)
    {
        var refund = await context.Refunds.AsNoTracking().Include(row => row.Payment)
            .SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            ?? throw new OperationNotFoundException("Refund", id);

        return (refund.Payment.MerchantId, new RefundData(
            refund.Id, refund.PaymentId, EnumText<PaymentStatus>.ToText(refund.Status), refund.Amount,
            EnumText<Currency>.ToText(refund.Payment.Currency)));
    }
}
