namespace FakeGateway;

public sealed record ChargeRequest(Guid Reference, long Amount, string Currency, string PaymentToken);

public sealed record Charge(string Id, Guid Reference, long Amount, string Currency, string Status, string? FailureCode);

/// <summary>Keeps one charge per reference, no matter how many times it is submitted.</summary>
public sealed class ChargeStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, (ChargeRequest Request, Charge Charge)> _charges = [];
    private readonly List<Charge> _created = [];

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

    /// <returns>The charge, or null if the reference belongs to a different request.</returns>
    public Charge? GetOrCreate(ChargeRequest request)
    {
        lock (_lock)
        {
            if (_charges.TryGetValue(request.Reference, out var stored))
            {
                return stored.Request == request ? stored.Charge : null;
            }

            var charge = Decide(request);
            _created.Add(charge);
            _charges.Add(request.Reference, (request, charge));
            return charge;
        }
    }

    private static Charge Decide(ChargeRequest request)
    {
        var approved = request.PaymentToken == "tok_success";

        return new Charge(
            $"ch_{Guid.NewGuid():N}", request.Reference, request.Amount, request.Currency,
            approved ? "approved" : "declined",
            approved ? null : "unsupported_token");
    }
}
