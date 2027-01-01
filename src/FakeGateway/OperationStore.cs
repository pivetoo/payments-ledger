using System.Text.Json.Serialization;

namespace FakeGateway;

public sealed record ChargeRequest(Guid Reference, long Amount, string Currency, string PaymentToken);

public sealed record RefundRequest(Guid Reference, string ChargeId, long Amount, string Currency);

/// <summary>A final charge or refund.</summary>
public sealed record Operation(
    string Id, Guid Reference, long Amount, string Currency, string Status, string? FailureCode,
    [property: JsonIgnore] DateTimeOffset CreatedAt)
{
    public static Operation Create(string prefix, Guid reference, long amount, string currency, string? failureCode) =>
        new($"{prefix}_{Guid.NewGuid():N}", reference, amount, currency,
            failureCode is null ? "approved" : "declined", failureCode, DateTimeOffset.UtcNow);
}

/// <summary>Keeps one charge or refund per reference, no matter how many times it is submitted.</summary>
public sealed class OperationStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, (object Request, Operation Operation)> _operations = [];
    private readonly List<(object Request, Operation Operation)> _created = [];
    private readonly Dictionary<Guid, int> _attempts = [];

    /// <summary>Counts what was really created, so a mistake in this class would show up as a duplicate.</summary>
    public Dictionary<Guid, int> CountByReference<TRequest>()
    {
        lock (_lock)
        {
            return _created.Where(created => created.Request is TRequest)
                .CountBy(created => created.Operation.Reference).ToDictionary();
        }
    }

    /// <param name="date">A day in UTC, or null for everything so far.</param>
    public (object Request, Operation Operation)[] GetApproved(DateOnly? date)
    {
        lock (_lock)
        {
            return [.. _created.Where(created => created.Operation.Status == "approved"
                && (date is null || DateOnly.FromDateTime(created.Operation.CreatedAt.UtcDateTime) == date))];
        }
    }

    public Operation? Find(Guid reference)
    {
        lock (_lock)
        {
            return _operations.TryGetValue(reference, out var stored) ? stored.Operation : null;
        }
    }

    /// <summary>A refund behaves according to the token of its charge.</summary>
    public string? FindToken(string chargeId)
    {
        lock (_lock)
        {
            return FindCharge(chargeId)?.Request.PaymentToken;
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
    public (Operation? Operation, bool Created) GetOrCharge(ChargeRequest request) =>
        GetOrCreate(request.Reference, request, () => Operation.Create(
            "ch", request.Reference, request.Amount, request.Currency, request.PaymentToken switch
            {
                Tokens.Success or Tokens.Slow or Tokens.Timeout or Tokens.Error or Tokens.DuplicateWebhook => null,
                Tokens.Declined => "card_declined",
                _ => "unsupported_token"
            }));

    /// <returns>The refund, or null if the reference belongs to a different request.</returns>
    public (Operation? Operation, bool Created) GetOrRefund(RefundRequest request) =>
        GetOrCreate(request.Reference, request, () => Operation.Create(
            "re", request.Reference, request.Amount, request.Currency, FindRefundFailure(request)));

    // Checks the total again, independently of the API, as a real gateway does.
    private string? FindRefundFailure(RefundRequest request)
    {
        if (FindCharge(request.ChargeId) is not { Operation.Status: "approved" } charge)
        {
            return "charge_not_found";
        }

        if (request.Currency != charge.Request.Currency)
        {
            return "currency_mismatch";
        }

        var refunded = _created
            .Where(created => created is { Request: RefundRequest refund, Operation.Status: "approved" }
                && refund.ChargeId == request.ChargeId)
            .Sum(created => created.Operation.Amount);

        return refunded + request.Amount > charge.Request.Amount ? "amount_exceeds_charge" : null;
    }

    private (ChargeRequest Request, Operation Operation)? FindCharge(string chargeId) => _created
        .Where(created => created.Operation.Id == chargeId && created.Request is ChargeRequest)
        .Select(created => ((ChargeRequest, Operation)?)((ChargeRequest)created.Request, created.Operation))
        .SingleOrDefault();

    private (Operation? Operation, bool Created) GetOrCreate(Guid reference, object request, Func<Operation> create)
    {
        lock (_lock)
        {
            if (_operations.TryGetValue(reference, out var stored))
            {
                return (stored.Request.Equals(request) ? stored.Operation : null, Created: false);
            }

            var created = (request, create());
            _created.Add(created);
            _operations.Add(reference, created);
            return (created.Item2, Created: true);
        }
    }
}
