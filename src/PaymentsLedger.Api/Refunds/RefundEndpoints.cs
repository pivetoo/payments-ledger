using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Api.Idempotency;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Api.Refunds;

public sealed record CreateRefundRequest
{
    /// <summary>In minor units. Leave it out to refund everything that remains.</summary>
    public long? Amount
    {
        get;
        init
        {
            field = value;
            HasNullAmount = value is null;
        }
    }

    /// <summary>
    /// True for <c>"amount": null</c>, which is more likely a mistake in the client than a full refund.
    /// </summary>
    [JsonIgnore]
    public bool HasNullAmount { get; private init; }
}

public sealed record RefundResponse(Guid Id, Guid PaymentId, string Status, long Amount, string Currency)
{
    public static RefundResponse From(Refund refund) => new(
        refund.Id,
        refund.PaymentId,
        EnumText<PaymentStatus>.ToText(refund.Status),
        refund.Amount,
        EnumText<Currency>.ToText(refund.Payment.Currency));
}

public static class RefundEndpoints
{
    public static void MapRefundEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/payments/{id:guid}/refunds", CreateAsync)
            .RequireAuthorization(Scopes.PaymentsWrite)
            .WithTags("Refunds")
            .WithSummary("Refund all or part of a payment")
            .Produces<RefundResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        endpoints.MapGet("/v1/refunds/{id:guid}", GetAsync)
            .RequireAuthorization(Scopes.PaymentsRead)
            .WithTags("Refunds")
            .WithSummary("Get a refund")
            .Produces<RefundResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> CreateAsync(
        Guid id,
        CreateRefundRequest request,
        [FromHeader(Name = IdempotencyHandler.HeaderName)] string? idempotencyKey,
        ClaimsPrincipal user,
        IdempotencyHandler idempotency,
        PaymentsDbContext context,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.HasNullAmount || request.Amount is < 1 or > Payment.MaxAmount)
        {
            errors["amount"] = [$"Must be an integer in minor units, from 1 to {Payment.MaxAmount}, or left out."];
        }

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
            merchantId, idempotencyKey!, $"POST /v1/payments/{id}/refunds", request, CreateRefundAsync,
            cancellationToken);

        async Task<RequestOutcome> CreateRefundAsync(CancellationToken token)
        {
            // Checked before locking, so that nobody can lock another merchant's payment.
            if (!await context.Payments.AnyAsync(row => row.Id == id && row.MerchantId == merchantId, token))
            {
                return Reject(StatusCodes.Status404NotFound, null);
            }

            // The lock makes concurrent refunds wait, so each one sees what the others reserved.
            var payment = (await context.LockPaymentAsync(id, token))!;

            if (payment.Status != PaymentStatus.Succeeded)
            {
                return Reject(StatusCodes.Status409Conflict, "Only payments that succeeded can be refunded.");
            }

            var amount = request.Amount ?? payment.RefundableAmount;

            if (amount == 0 || amount > payment.RefundableAmount)
            {
                return Reject(
                    StatusCodes.Status422UnprocessableEntity,
                    $"The amount that can still be refunded is {payment.RefundableAmount}.");
            }

            var now = timeProvider.GetUtcNow();
            var refund = Refund.Create(payment, amount, now);
            context.Refunds.Add(refund);
            context.OutboxMessages.Add(OutboxMessage.For(PaymentEvent.Created(refund), now));

            return new AcceptedResource($"/v1/refunds/{refund.Id}", RefundResponse.From(refund));
        }
    }

    private static async Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal user, PaymentsDbContext context, CancellationToken cancellationToken)
    {
        var merchantId = user.GetMerchantId();
        var refund = await context.Refunds.AsNoTracking().Include(row => row.Payment)
            .SingleOrDefaultAsync(row => row.Id == id && row.Payment.MerchantId == merchantId, cancellationToken);

        return refund is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(RefundResponse.From(refund));
    }

    private static RejectedRequest Reject(int statusCode, string? detail) =>
        new(Results.Problem(detail, statusCode: statusCode));
}
