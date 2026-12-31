using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Api.Idempotency;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Api.Payments;

public static class PaymentEndpoints
{
    private const string BasePath = "/v1/payments";
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;

    public static void MapPaymentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(BasePath).WithTags("Payments");

        group.MapPost("", CreateAsync)
            .RequireAuthorization(Scopes.PaymentsWrite)
            .WithSummary("Create a payment")
            .Produces<PaymentResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("{id:guid}", GetAsync)
            .RequireAuthorization(Scopes.PaymentsRead)
            .WithSummary("Get a payment")
            .Produces<PaymentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("", ListAsync)
            .RequireAuthorization(Scopes.PaymentsRead)
            .WithSummary("List payments, newest first")
            .Produces<PaymentListResponse>()
            .ProducesValidationProblem();
    }

    private static async Task<IResult> CreateAsync(
        CreatePaymentRequest request,
        [FromHeader(Name = IdempotencyHandler.HeaderName)] string? idempotencyKey,
        ClaimsPrincipal user,
        IdempotencyHandler idempotency,
        PaymentsDbContext context,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = request.Validate();

        if (!IdempotencyHandler.IsValidKey(idempotencyKey))
        {
            errors[IdempotencyHandler.HeaderName] = ["This header is required, with up to 255 ASCII characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var merchantId = user.GetMerchantId();

        return await idempotency.ExecuteAsync(
            merchantId, idempotencyKey!, $"POST {BasePath}", request, CreatePaymentAsync, cancellationToken);

        async Task<AcceptedResource> CreatePaymentAsync(CancellationToken token)
        {
            var merchant = await context.Merchants.SingleAsync(row => row.Id == merchantId, token);
            var now = timeProvider.GetUtcNow();
            var payment = Payment.Create(
                merchant, request.Amount!.Value, EnumText<Currency>.FromText(request.Currency!),
                request.Reference!, request.PaymentToken!, FakeGatewayClient.Provider, now);

            // Stored with the payment, so there is never a payment without its event or the opposite.
            context.Payments.Add(payment);
            context.OutboxMessages.Add(OutboxMessage.For(PaymentEvent.Created(payment), now));

            return new AcceptedResource($"{BasePath}/{payment.Id}", PaymentResponse.From(payment));
        }
    }

    private static async Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal user, PaymentsDbContext context, CancellationToken cancellationToken)
    {
        var merchantId = user.GetMerchantId();
        var payment = await context.Payments.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == id && row.MerchantId == merchantId, cancellationToken);

        // The same answer for a payment that does not exist and one that belongs to another merchant.
        return payment is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(PaymentResponse.From(payment));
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

        if (!EnumText<PaymentStatus>.TryFromText(status, out var parsedStatus) && !string.IsNullOrEmpty(status))
        {
            errors["status"] = ["Must be pending, processing, succeeded or failed."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var merchantId = user.GetMerchantId();
        var query = context.Payments.AsNoTracking().Where(payment => payment.MerchantId == merchantId);

        if (!string.IsNullOrEmpty(status))
        {
            query = query.Where(payment => payment.Status == parsedStatus);
        }

        if (cursor is { } lastId)
        {
            query = query.Where(payment => payment.Id < lastId);
        }

        // One extra row tells whether there is another page.
        var payments = await query.OrderByDescending(payment => payment.Id)
            .Take(pageSize + 1).ToListAsync(cancellationToken);
        var page = payments.Take(pageSize).Select(PaymentResponse.From).ToArray();

        return Results.Ok(new PaymentListResponse(page, payments.Count > pageSize ? page[^1].Id : null));
    }
}
