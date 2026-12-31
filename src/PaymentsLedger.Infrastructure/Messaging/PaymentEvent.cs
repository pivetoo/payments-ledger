using System.Text.Json.Serialization;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Infrastructure.Messaging;

/// <summary>Something that happened to a payment or to one of its refunds. The type is also the routing key.</summary>
public sealed record PaymentEvent(
    [property: JsonIgnore] string Type,
    [property: JsonPropertyName("payment_id")] Guid PaymentId,
    [property: JsonPropertyName("refund_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RefundId = null)
{
    public const string CreatedType = "payment.created";
    public const string SucceededType = "payment.succeeded";
    public const string FailedType = "payment.failed";
    public const string RefundCreatedType = "refund.created";
    public const string RefundSucceededType = "refund.succeeded";
    public const string RefundFailedType = "refund.failed";

    public static PaymentEvent Created(Payment payment) => new(CreatedType, payment.Id);

    public static PaymentEvent Succeeded(Payment payment) => new(SucceededType, payment.Id);

    public static PaymentEvent Failed(Payment payment) => new(FailedType, payment.Id);

    public static PaymentEvent Created(Refund refund) => new(RefundCreatedType, refund.PaymentId, refund.Id);

    public static PaymentEvent Succeeded(Refund refund) => new(RefundSucceededType, refund.PaymentId, refund.Id);

    public static PaymentEvent Failed(Refund refund) => new(RefundFailedType, refund.PaymentId, refund.Id);
}
