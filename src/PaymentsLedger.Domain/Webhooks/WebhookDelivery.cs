namespace PaymentsLedger.Domain.Webhooks;

public enum DeliveryStatus
{
    Pending = 1,
    Delivered,
    Failed
}

/// <summary>One event to be sent to one endpoint, until the merchant accepts it or the attempts run out.</summary>
public sealed class WebhookDelivery
{
    /// <summary>The wait after each failed attempt, about 24 hours in total.</summary>
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2),
        TimeSpan.FromHours(4), TimeSpan.FromHours(7), TimeSpan.FromHours(10)
    ];

    private const double MaxJitter = 0.1;

    private WebhookDelivery()
    {
    }

    public Guid Id { get; private set; }

    public Guid EndpointId { get; private set; }

    public WebhookEndpoint Endpoint { get; private set; } = null!;

    /// <summary>The same for every endpoint and every attempt, so the merchant can ignore repeated events.</summary>
    public Guid EventId { get; private set; }

    public string EventType { get; private set; } = null!;

    /// <summary>The exact body to send.</summary>
    public string Payload { get; private set; } = null!;

    /// <summary>The result of the last attempt, or pending while there is another one to make.</summary>
    public DeliveryStatus Status { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>While a worker is sending, when another worker may assume that it stopped.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>Null if the merchant did not answer.</summary>
    public int? LastResponseCode { get; private set; }

    /// <summary>The next attempt was requested by the merchant and has no automatic retries.</summary>
    public bool ManualRetry { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Changes with every update, so that two workers cannot overwrite each other's result.</summary>
    public uint Version { get; private set; }

    public static WebhookDelivery Create(
        Guid endpointId, Guid eventId, string eventType, string payload, DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(now),
            EndpointId = endpointId,
            EventId = eventId,
            EventType = eventType,
            Payload = payload,
            Status = DeliveryStatus.Pending,
            NextAttemptAt = now,
            CreatedAt = now
        };

    /// <summary>Keeps other workers away until the given time.</summary>
    public void Claim(DateTimeOffset until)
    {
        EnsurePending();
        NextAttemptAt = until;
    }

    /// <param name="responseCode">The HTTP status, or null if there was no answer.</param>
    /// <param name="jitter">
    /// A random number from 0 to 1, which spreads out retries that would otherwise all happen at the same time.
    /// </param>
    public void RecordAttempt(int? responseCode, DateTimeOffset now, double jitter)
    {
        EnsurePending();
        Attempts++;
        LastResponseCode = responseCode;

        if (responseCode is >= 200 and <= 299)
        {
            Status = DeliveryStatus.Delivered;
            NextAttemptAt = null;
        }
        else if (ManualRetry || Attempts > RetryDelays.Length)
        {
            Status = DeliveryStatus.Failed;
            NextAttemptAt = null;
        }
        else
        {
            NextAttemptAt = now + (RetryDelays[Attempts - 1] * (1 + (MaxJitter * jitter)));
        }
    }

    /// <summary>Makes one more attempt, now.</summary>
    public void Retry(DateTimeOffset now)
    {
        if (Status == DeliveryStatus.Pending)
        {
            throw new InvalidOperationException($"Delivery {Id} is still pending.");
        }

        Status = DeliveryStatus.Pending;
        NextAttemptAt = now;
        ManualRetry = true;
    }

    private void EnsurePending()
    {
        if (Status != DeliveryStatus.Pending)
        {
            throw new InvalidOperationException($"Delivery {Id} is already {Status}.");
        }
    }
}
