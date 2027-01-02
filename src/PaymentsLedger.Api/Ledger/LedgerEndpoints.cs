using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Api.Ledger;

/// <param name="Amount">In minor units. Negative when the merchant owes the platform.</param>
public sealed record BalanceResponse(string Currency, long Amount);

public sealed record BalanceListResponse(IReadOnlyList<BalanceResponse> Data);

/// <param name="MerchantId">Only accounts that belong to a merchant have one.</param>
public sealed record EntryResponse(string Account, Guid? MerchantId, string Direction, long Amount, string Currency);

/// <param name="SourceId">The payment or refund that caused the journal.</param>
/// <param name="PaymentId">The same as the source, or the payment of the refund.</param>
public sealed record JournalResponse(
    Guid Id, string EventType, Guid SourceId, Guid PaymentId, DateTimeOffset OccurredAt,
    IReadOnlyList<EntryResponse> Entries);

public sealed record JournalListResponse(IReadOnlyList<JournalResponse> Data, Guid? NextCursor);

public static class LedgerEndpoints
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;

    public static void MapLedgerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1").WithTags("Ledger");

        group.MapGet("balances", GetBalancesAsync)
            .RequireAuthorization(Scopes.PaymentsRead)
            .WithSummary("Get what the platform owes the merchant in each currency")
            .Produces<BalanceListResponse>();

        group.MapGet("ledger/journals", ListJournalsAsync)
            .RequireAuthorization(Scopes.LedgerAdmin)
            .WithSummary("List journals, newest first")
            .Produces<JournalListResponse>()
            .ProducesValidationProblem();
    }

    private static async Task<IResult> GetBalancesAsync(
        ClaimsPrincipal user, LedgerBalances balances, CancellationToken cancellationToken)
    {
        var rows = await balances.GetForMerchantAsync(user.GetMerchantId(), cancellationToken);

        return Results.Ok(new BalanceListResponse([.. rows
            .Select(row => new BalanceResponse(EnumText<Currency>.ToText(row.Currency), row.Amount))
            .OrderBy(row => row.Currency, StringComparer.Ordinal)]));
    }

    /// <param name="paymentId">Only the journals of this payment and its refunds.</param>
    /// <param name="cursor">The <c>next_cursor</c> of the previous page.</param>
    private static async Task<IResult> ListJournalsAsync(
        [FromQuery(Name = "payment_id")] Guid? paymentId, Guid? cursor, int? limit,
        LedgerReader reader, CancellationToken cancellationToken)
    {
        var pageSize = limit ?? DefaultPageSize;

        if (pageSize is < 1 or > MaxPageSize)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["limit"] = [$"Must be from 1 to {MaxPageSize}."]
            });
        }

        // One extra row tells whether there is another page.
        var journals = await reader.ListJournalsAsync(paymentId, cursor, pageSize + 1, cancellationToken);
        var page = journals.Take(pageSize).Select(Describe).ToArray();

        return Results.Ok(new JournalListResponse(page, journals.Count > pageSize ? page[^1].Id : null));
    }

    private static JournalResponse Describe(JournalDetails details) => new(
        details.Journal.Id,
        EnumText<JournalEventType>.ToText(details.Journal.EventType),
        details.Journal.SourceId,
        details.PaymentId,
        details.Journal.OccurredAt,
        [.. details.Entries.Select(entry => new EntryResponse(
            EnumText<AccountCode>.ToText(entry.Account),
            entry.MerchantId,
            EnumText<EntryDirection>.ToText(entry.Direction),
            entry.Amount,
            EnumText<Currency>.ToText(entry.Currency)))]);
}
