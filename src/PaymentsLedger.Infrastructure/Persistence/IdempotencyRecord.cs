namespace PaymentsLedger.Infrastructure.Persistence;

/// <summary>The response to an accepted request, returned again when the request is repeated.</summary>
public sealed class IdempotencyRecord
{
    public required Guid MerchantId { get; init; }

    public required string Key { get; init; }

    public required byte[] RequestHash { get; init; }

    public required int ResponseStatus { get; init; }

    public required string ResponseLocation { get; init; }

    public required string ResponseBody { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}
