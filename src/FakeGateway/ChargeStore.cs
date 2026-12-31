namespace FakeGateway;

public sealed record ChargeRequest(Guid Reference, long Amount, string Currency, string PaymentToken);

public sealed record Charge(string Id, Guid Reference, long Amount, string Currency, string Status, string? FailureCode);

/// <summary>Keeps one charge per reference, no matter how many times it is submitted.</summary>
public sealed class ChargeStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, (ChargeRequest Request, Charge Charge)> _charges = [];
    private readonly List<Charge> _created = [];
    private readonly Dictionary<Guid, int> _attempts = [];

    /// <summary>Counts what was really created, so a mistake in this class would show up as a double charge.</summary>
    public Dictionary<Guid, int> CountByReference()
    {
        lock (_lock)
        {
            return _created.CountBy(charge => charge.Reference).ToDictionary();
        }
    }

    public Charge? Find(Guid reference)
    {
        lock (_lock)
        {
            return _charges.TryGetValue(reference, out var stored) ? stored.Charge : null;
        }
    }

    /// <summary>Counts how many times a reference was submitted, including this one.</summary>
    public int CountAttempt(Guid reference)
    {
        lock (_lock)
        {
            return _attempts[reference] = _attempts.GetValueOrDefault(reference) + 1;
        }
    }

    /// <returns>The charge, or null if the reference belongs to a different request.</returns>
    public (Charge? Charge, bool Created) GetOrCreate(ChargeRequest request)
    {
        lock (_lock)
        {
            if (_charges.TryGetValue(request.Reference, out var stored))
            {
                return (stored.Request == request ? stored.Charge : null, Created: false);
            }

            var charge = Decide(request);
            _created.Add(charge);
            _charges.Add(request.Reference, (request, charge));
            return (charge, Created: true);
        }
    }

    private static Charge Decide(ChargeRequest request)
    {
        var failureCode = request.PaymentToken switch
        {
            Tokens.Success or Tokens.Slow or Tokens.Timeout or Tokens.Error or Tokens.DuplicateWebhook => null,
            Tokens.Declined => "card_declined",
            _ => "unsupported_token"
        };

        return new Charge(
            $"ch_{Guid.NewGuid():N}", request.Reference, request.Amount, request.Currency,
            failureCode is null ? "approved" : "declined", failureCode);
    }
}
