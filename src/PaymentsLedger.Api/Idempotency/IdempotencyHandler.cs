using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Api.Idempotency;

/// <summary>What happened to a request that was valid on its own.</summary>
public abstract record RequestOutcome;

/// <summary>Something was created: where to find it and how to describe it.</summary>
public sealed record AcceptedResource(string Location, object Body) : RequestOutcome;

/// <summary>Nothing changes and nothing is stored, so the same key can be used again.</summary>
public sealed record RejectedRequest(IResult Response) : RequestOutcome;

/// <summary>Makes sure that repeating a request does not repeat its effect.</summary>
public sealed class IdempotencyHandler(
    PaymentsDbContext context, TimeProvider timeProvider, IOptions<JsonOptions> jsonOptions)
{
    public const string HeaderName = "Idempotency-Key";

    private const int MaxKeyLength = 255;

    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions HashOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= MaxKeyLength && key.All(c => c is >= ' ' and <= '~');

    /// <param name="operation">Method and path, so one key cannot be reused across operations.</param>
    /// <param name="create">
    /// Adds the changes to the shared <see cref="PaymentsDbContext"/> without saving. They are committed
    /// together with the idempotency record.
    /// </param>
    public async Task<IResult> ExecuteAsync<TRequest>(
        Guid merchantId, string key, string operation, TRequest request,
        Func<CancellationToken, Task<RequestOutcome>> create, CancellationToken cancellationToken)
    {
        var requestHash = Hash(operation, request);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // The lock ends with the transaction, so a crash can never leave a key stuck.
        if (!await TryLockAsync(merchantId, key, cancellationToken))
        {
            return Results.Problem(
                "Another request with this idempotency key is still running. Try again shortly.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var record = await context.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(row => row.MerchantId == merchantId && row.Key == key, cancellationToken);
        var now = timeProvider.GetUtcNow();

        if (record is not null && record.ExpiresAt > now)
        {
            return record.RequestHash.AsSpan().SequenceEqual(requestHash)
                ? new StoredResponse(record)
                : Results.Problem(
                    "This idempotency key was already used for a different request.",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (record is not null)
        {
            // A direct delete does not mind if the worker's cleanup removed the row first.
            await context.IdempotencyRecords
                .Where(row => row.MerchantId == merchantId && row.Key == key)
                .ExecuteDeleteAsync(cancellationToken);
        }

        var outcome = await create(cancellationToken);

        if (outcome is not AcceptedResource resource)
        {
            // Leaving without a commit also undoes the removal of an expired key, which is harmless.
            return ((RejectedRequest)outcome).Response;
        }

        var newRecord = new IdempotencyRecord
        {
            MerchantId = merchantId,
            Key = key,
            RequestHash = requestHash,
            ResponseStatus = StatusCodes.Status202Accepted,
            ResponseLocation = resource.Location,
            ResponseBody = Serialize(resource.Body),
            ExpiresAt = now + KeyLifetime
        };
        context.IdempotencyRecords.Add(newRecord);

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new StoredResponse(newRecord);
    }

    private async Task<bool> TryLockAsync(Guid merchantId, string key, CancellationToken cancellationToken)
    {
        var name = $"{merchantId}:{key}";
        var acquired = await context.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({name}, 0)) AS \"Value\"")
            .ToListAsync(cancellationToken);

        return acquired.Single();
    }

    // Hashing the parsed request, not the raw text, ignores differences in spacing and field order.
    // Leaving out missing fields keeps stored hashes valid when a new optional field is added.
    private static byte[] Hash<TRequest>(string operation, TRequest request) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{operation}\n{JsonSerializer.Serialize(request, HashOptions)}"));

    private string Serialize(object value) =>
        JsonSerializer.Serialize(value, value.GetType(), jsonOptions.Value.SerializerOptions);

    /// <summary>Used for first and repeated responses alike, so both are identical.</summary>
    private sealed class StoredResponse(IdempotencyRecord record) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = record.ResponseStatus;
            httpContext.Response.Headers.Location = record.ResponseLocation;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            return httpContext.Response.WriteAsync(record.ResponseBody, httpContext.RequestAborted);
        }
    }
}
