using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Webhooks;

namespace PaymentsLedger.Api.Webhooks;

public sealed record RegisterEndpointRequest(string? Url);

/// <param name="Secret">Signs every webhook sent to this endpoint. It is not shown again.</param>
public sealed record RegisteredEndpointResponse(Guid Id, string Url, string Secret);

public sealed record DeliveryResponse(
    Guid Id, Guid EndpointId, Guid EventId, string EventType, string Status, int Attempts,
    int? LastResponseCode, DateTimeOffset? NextAttemptAt, DateTimeOffset CreatedAt)
{
    public static DeliveryResponse From(WebhookDelivery delivery) => new(
        delivery.Id,
        delivery.EndpointId,
        delivery.EventId,
        delivery.EventType,
        EnumText<DeliveryStatus>.ToText(delivery.Status),
        delivery.Attempts,
        delivery.LastResponseCode,
        delivery.NextAttemptAt,
        delivery.CreatedAt);
}

public sealed record DeliveryListResponse(IReadOnlyList<DeliveryResponse> Data, Guid? NextCursor);

public static class MerchantWebhookEndpoints
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;
    private const int SecretSize = 32;

    public static void MapMerchantWebhooks(this WebApplication app)
    {
        // Created now so that the API does not start with a key that is missing or not valid.
        app.Services.GetRequiredService<SecretProtector>();

        var group = app.MapGroup("/v1").WithTags("Webhooks");

        group.MapPost("/webhook-endpoints", RegisterAsync)
            .RequireAuthorization(Scopes.PaymentsWrite)
            .WithSummary("Register an address to be told about final results")
            .Produces<RegisteredEndpointResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        group.MapGet("/webhook-deliveries", ListAsync)
            .RequireAuthorization(Scopes.PaymentsRead)
            .WithSummary("List webhook deliveries, newest first")
            .Produces<DeliveryListResponse>()
            .ProducesValidationProblem();

        group.MapPost("/webhook-deliveries/{id:guid}/retry", RetryAsync)
            .RequireAuthorization(Scopes.PaymentsWrite)
            .WithSummary("Send a finished delivery again, once")
            .Produces<DeliveryResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> RegisterAsync(
        RegisterEndpointRequest request, ClaimsPrincipal user, HttpResponse response, PaymentsDbContext context,
        SecretProtector protector, IHostEnvironment environment, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var allowHttp = environment.IsDevelopment();

        if (!WebhookEndpoint.IsValidUrl(request.Url, allowHttp))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["url"] =
                [
                    $"Must be an absolute {(allowHttp ? "http or https" : "https")} URL, with up to "
                    + $"{WebhookEndpoint.MaxUrlLength} characters and no credentials or fragment."
                ]
            });
        }

        var now = timeProvider.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        var secret = $"whsec_{Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretSize))}";

        context.WebhookEndpoints.Add(new WebhookEndpoint(
            id, user.GetMerchantId(), request.Url!, protector.Encrypt(secret, id), now));
        await context.SaveChangesAsync(cancellationToken);

        response.Headers.CacheControl = "no-store";
        return Results.Json(
            new RegisteredEndpointResponse(id, request.Url!, secret), statusCode: StatusCodes.Status201Created);
    }

    /// <param name="cursor">The <c>next_cursor</c> of the previous page.</param>
    private static async Task<IResult> ListAsync(
        string? status, Guid? cursor, int? limit,
        ClaimsPrincipal user, PaymentsDbContext context, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var pageSize = limit ?? DefaultPageSize;

        if (pageSize is < 1 or > MaxPageSize)
        {
            errors["limit"] = [$"Must be from 1 to {MaxPageSize}."];
        }

        if (!EnumText<DeliveryStatus>.TryFromText(status, out var parsedStatus) && !string.IsNullOrEmpty(status))
        {
            errors["status"] = ["Must be pending, delivered or failed."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var merchantId = user.GetMerchantId();
        var query = context.WebhookDeliveries.AsNoTracking()
            .Where(delivery => delivery.Endpoint.MerchantId == merchantId);

        if (!string.IsNullOrEmpty(status))
        {
            query = query.Where(delivery => delivery.Status == parsedStatus);
        }

        if (cursor is { } lastId)
        {
            query = query.Where(delivery => delivery.Id < lastId);
        }

        // One extra row tells whether there is another page.
        var deliveries = await query.OrderByDescending(delivery => delivery.Id)
            .Take(pageSize + 1).ToListAsync(cancellationToken);
        var page = deliveries.Take(pageSize).Select(DeliveryResponse.From).ToArray();

        return Results.Ok(new DeliveryListResponse(page, deliveries.Count > pageSize ? page[^1].Id : null));
    }

    private static async Task<IResult> RetryAsync(
        Guid id, ClaimsPrincipal user, PaymentsDbContext context, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var merchantId = user.GetMerchantId();
        var delivery = await context.WebhookDeliveries.Include(row => row.Endpoint)
            .SingleOrDefaultAsync(row => row.Id == id && row.Endpoint.MerchantId == merchantId, cancellationToken);

        if (delivery is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        if (!delivery.Endpoint.Active)
        {
            return Results.Problem("The endpoint is not active.", statusCode: StatusCodes.Status409Conflict);
        }

        if (delivery.Status == DeliveryStatus.Pending)
        {
            return StillPending();
        }

        delivery.Retry(timeProvider.GetUtcNow());

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request did the same a moment ago.
            return StillPending();
        }

        return Results.Json(DeliveryResponse.From(delivery), statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult StillPending() => Results.Problem(
        "This delivery is still pending and will be sent without a retry.", statusCode: StatusCodes.Status409Conflict);
}
