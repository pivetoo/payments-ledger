using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Settlements;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Settlements;

namespace PaymentsLedger.Api.Settlements;

/// <param name="EarlierLinesResolved">Lines of earlier files that were missing in the ledger and no longer are.</param>
public sealed record SettlementResponse(
    Guid Id, string Provider, DateTimeOffset ImportedAt, int Lines, int Matched, int AmountMismatch,
    int MissingInLedger, int AlreadySettled, int EarlierLinesResolved);

public sealed record ReconciliationSummary(
    int Matched, int AmountMismatch, int MissingInLedger, int AlreadySettled, int MissingInSettlement);

public sealed record DiscrepancyResponse(
    int LineNumber, string Result, string GatewayReference, string Type, long GrossAmount, string Currency,
    Guid? PaymentId, long? ExpectedAmount, string? ExpectedCurrency);

public sealed record MissingInSettlementResponse(
    string Type, Guid Id, Guid PaymentId, string GatewayReference, long Amount, string Currency,
    DateTimeOffset SucceededAt);

/// <param name="MissingInSettlement">The oldest ones. The summary counts all of them.</param>
public sealed record ReconciliationResponse(
    Guid SettlementId, string Provider, DateTimeOffset ImportedAt, ReconciliationSummary Summary,
    IReadOnlyList<DiscrepancyResponse> Discrepancies, IReadOnlyList<MissingInSettlementResponse> MissingInSettlement);

public static class SettlementEndpoints
{
    private const string BasePath = "/v1/settlements";
    private const int MaxFileSize = 1024 * 1024;

    public static void MapSettlementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(BasePath).RequireAuthorization(Scopes.LedgerAdmin).WithTags("Settlements");

        group.MapPost("", ImportAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxFileSize))
            .Accepts<string>("text/csv")
            .WithSummary("Import a settlement file")
            .Produces<SettlementResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("{id:guid}/reconciliation", GetReconciliationAsync)
            .WithSummary("Compare a settlement file with the ledger")
            .Produces<ReconciliationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <param name="provider">The gateway that produced the file.</param>
    private static async Task<IResult> ImportAsync(
        string? provider, HttpRequest request, HttpResponse response, SettlementImporter importer,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (provider != FakeGatewayClient.Provider)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["provider"] = [$"Must be {FakeGatewayClient.Provider}."]
            });
        }

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, cancellationToken);
        var content = body.ToArray();
        var file = SettlementFile.Parse(content, timeProvider.GetUtcNow());

        if (file.Errors.Count > 0)
        {
            return Results.ValidationProblem(
                file.Errors.ToDictionary(error => $"line {error.LineNumber}", error => new[] { error.Message }),
                "The file is not valid and nothing was imported.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        switch (await importer.ImportAsync(provider, SHA256.HashData(content), file.Entries, cancellationToken))
        {
            case ImportedSettlement imported:
                return Describe(imported);

            case RepeatedSettlement repeated:
                // The id helps a client that did not receive the first answer.
                return Results.Problem(
                    "This file was already imported.", statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["settlement_id"] = repeated.SettlementId });

            default:
                response.Headers.RetryAfter = "30";
                return Results.Problem(
                    "Another import is running. Nothing was imported, so try again shortly.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult Describe(ImportedSettlement import)
    {
        var settlement = import.Settlement;
        return Results.Created($"{BasePath}/{settlement.Id}/reconciliation", new SettlementResponse(
            settlement.Id, settlement.Provider, settlement.ImportedAt, settlement.Lines.Count,
            Count(SettlementResult.Matched), Count(SettlementResult.AmountMismatch),
            Count(SettlementResult.MissingInLedger), Count(SettlementResult.AlreadySettled),
            import.EarlierLinesResolved));

        int Count(SettlementResult result) => settlement.Lines.Count(line => line.Result == result);
    }

    private static async Task<IResult> GetReconciliationAsync(
        Guid id, ReconciliationReader reader, CancellationToken cancellationToken)
    {
        if (await reader.ReadAsync(id, cancellationToken) is not { } report)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        return Results.Ok(new ReconciliationResponse(
            report.Settlement.Id,
            report.Settlement.Provider,
            report.Settlement.ImportedAt,
            new ReconciliationSummary(
                Count(SettlementResult.Matched), Count(SettlementResult.AmountMismatch),
                Count(SettlementResult.MissingInLedger), Count(SettlementResult.AlreadySettled),
                report.UnsettledCount),
            [.. report.Discrepancies.Select(row => new DiscrepancyResponse(
                row.Line.LineNumber,
                EnumText<SettlementResult>.ToText(row.Line.Result),
                row.Line.GatewayReference,
                EnumText<SettlementLineType>.ToText(row.Line.Type),
                row.Line.GrossAmount,
                EnumText<Currency>.ToText(row.Line.Currency),
                row.PaymentId,
                row.ExpectedAmount,
                row.ExpectedCurrency is { } currency ? EnumText<Currency>.ToText(currency) : null))],
            [.. report.Unsettled.Select(row => new MissingInSettlementResponse(
                EnumText<SettlementLineType>.ToText(row.Type),
                row.Id,
                row.PaymentId,
                row.GatewayReference,
                row.Amount,
                EnumText<Currency>.ToText(row.Currency),
                row.SucceededAt))]));

        int Count(SettlementResult result) => report.Counts.GetValueOrDefault(result);
    }
}
