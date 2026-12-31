using System.Diagnostics;
using System.Text.Json;

namespace PaymentsLedger.Infrastructure.Messaging;

/// <summary>An event waiting to be published. It is stored in the same transaction as the change it describes.</summary>
public sealed class OutboxMessage
{
    private OutboxMessage()
    {
    }

    /// <summary>Also the message id seen by consumers, which use it to ignore repeated deliveries.</summary>
    public Guid Id { get; private set; }

    public string Type { get; private set; } = null!;

    public string Payload { get; private set; } = null!;

    /// <summary>Lets a trace continue from the request that caused the event.</summary>
    public string? TraceContext { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }

    public int Attempts { get; private set; }

    public static OutboxMessage For(PaymentEvent paymentEvent, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Type = paymentEvent.Type,
        Payload = JsonSerializer.Serialize(paymentEvent),
        TraceContext = Activity.Current?.Id,
        CreatedAt = now
    };

    public void MarkAttempt() => Attempts++;

    public void MarkPublished(DateTimeOffset now) => PublishedAt = now;
}

/// <summary>Records that a consumer has finished with a message, so a repeated delivery is ignored.</summary>
public sealed class InboxMessage
{
    public required string Consumer { get; init; }

    public required Guid MessageId { get; init; }

    public required DateTimeOffset ProcessedAt { get; init; }
}
