using System.Collections.Concurrent;

namespace FakeGateway;

public sealed record ChargeRequest(Guid Reference, long Amount, string Currency, string PaymentToken);

public sealed record Charge(string Id, Guid Reference, long Amount, string Currency, string Status, string? FailureCode);

/// <summary>Keeps one charge per reference, no matter how many times it is submitted.</summary>
public sealed class ChargeStore
{
    private readonly ConcurrentDictionary<Guid, (ChargeRequest Request, Charge Charge)> _charges = new();

    public Dictionary<Guid, int> CountByReference() =>
        _charges.Values.GroupBy(stored => stored.Charge.Reference).ToDictionary(group => group.Key, group => group.Count());

    public Charge? Find(Guid reference) =>
        _charges.TryGetValue(reference, out var stored) ? stored.Charge : null;

    /// <returns>The charge, or null if the reference belongs to a different request.</returns>
    public Charge? GetOrCreate(ChargeRequest request)
    {
        var stored = _charges.GetOrAdd(request.Reference, _ => (request, Decide(request)));

        return stored.Request == request ? stored.Charge : null;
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
