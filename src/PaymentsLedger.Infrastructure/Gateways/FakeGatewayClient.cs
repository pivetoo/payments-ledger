using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Webhooks;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.Infrastructure.Gateways;

public sealed class FakeGatewayClient(
    HttpClient httpClient, FakeGatewayOptions options, TimeProvider timeProvider, ILogger<FakeGatewayClient> logger)
    : IPaymentGateway
{
    public const string Provider = "fake";

    public Task<GatewayResult> ChargeAsync(GatewayCharge charge, CancellationToken cancellationToken) =>
        SendAsync(
            charge.Reference,
            token => httpClient.PostAsJsonAsync(
                "/charges",
                new ChargeRequest(
                    charge.Reference, charge.Amount, EnumText<Currency>.ToText(charge.Currency),
                    charge.PaymentToken),
                token),
            cancellationToken);

    public Task<GatewayResult> RefundAsync(GatewayRefund refund, CancellationToken cancellationToken) =>
        SendAsync(
            refund.Reference,
            token => httpClient.PostAsJsonAsync(
                "/refunds",
                new RefundRequest(
                    refund.Reference, refund.ChargeReference, refund.Amount,
                    EnumText<Currency>.ToText(refund.Currency)),
                token),
            cancellationToken);

    public Task<GatewayResult> FindAsync(Guid reference, CancellationToken cancellationToken) =>
        SendAsync(
            reference,
            token => httpClient.GetAsync($"/operations/{reference}", token),
            cancellationToken,
            notFound: GatewayResult.NotFound);

    public GatewayWebhook ReadWebhook(string? signature, ReadOnlySpan<byte> body)
    {
        if (!WebhookSignature.IsValid(signature, body, options.WebhookSecret, timeProvider.GetUtcNow()))
        {
            return new GatewayWebhook(IsAuthentic: false);
        }

        try
        {
            var operation = JsonSerializer.Deserialize<OperationResponse>(body);

            return new GatewayWebhook(
                IsAuthentic: true, operation?.Reference ?? Guid.Empty, ToResult(operation));
        }
        catch (JsonException)
        {
            return new GatewayWebhook(IsAuthentic: true);
        }
    }

    /// <returns>The result, or null when the answer is not definite.</returns>
    private static GatewayResult? ToResult(OperationResponse? operation) => operation switch
    {
        { Status: "approved", Id: { Length: > 0 } id } => GatewayResult.Approved(id),
        { Status: "declined" } =>
            GatewayResult.Declined(operation.Id, operation.FailureCode ?? "declined"),
        _ => null
    };

    // Anything other than a clear answer is Unknown: a timeout or an error does not mean the operation failed.
    private async Task<GatewayResult> SendAsync(
        Guid reference, Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken,
        GatewayResult? notFound = null)
    {
        try
        {
            using var response = await send(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound && notFound is not null)
            {
                return notFound;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var operation = await response.Content.ReadFromJsonAsync<OperationResponse>(cancellationToken);

                if (ToResult(operation) is { } result)
                {
                    return result;
                }
            }

            logger.LogWarning(
                "The gateway gave no definite answer for {Reference}: HTTP {StatusCode}",
                reference, (int)response.StatusCode);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(exception, "The gateway gave no definite answer for {Reference}", reference);
        }

        return GatewayResult.Unknown;
    }

    private sealed record ChargeRequest(
        [property: JsonPropertyName("reference")] Guid Reference,
        [property: JsonPropertyName("amount")] long Amount,
        [property: JsonPropertyName("currency")] string Currency,
        [property: JsonPropertyName("payment_token")] string PaymentToken);

    private sealed record RefundRequest(
        [property: JsonPropertyName("reference")] Guid Reference,
        [property: JsonPropertyName("charge_id")] string ChargeId,
        [property: JsonPropertyName("amount")] long Amount,
        [property: JsonPropertyName("currency")] string Currency);

    private sealed record OperationResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("reference")] Guid Reference,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("failure_code")] string? FailureCode);
}
