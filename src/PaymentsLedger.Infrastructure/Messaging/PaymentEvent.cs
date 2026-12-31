using System.Text.Json.Serialization;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Infrastructure.Messaging;

/// <summary>Something that happened to a payment. The type is also the routing key.</summary>
public sealed record PaymentEvent(
    [property: JsonIgnore] string Type,
    [property: JsonPropertyName("payment_id")] Guid PaymentId)
{
    public const string CreatedType = "payment.created";
    public const string SucceededType = "payment.succeeded";
    public const string FailedType = "payment.failed";

    public static PaymentEvent Created(Payment payment) => new(CreatedType, payment.Id);

    public static PaymentEvent Succeeded(Payment payment) => new(SucceededType, payment.Id);

    public static PaymentEvent Failed(Payment payment) => new(FailedType, payment.Id);
}
