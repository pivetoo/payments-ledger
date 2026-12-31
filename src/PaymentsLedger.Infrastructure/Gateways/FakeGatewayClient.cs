using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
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

    public Task<GatewayResult> FindChargeAsync(Guid reference, CancellationToken cancellationToken) =>
        SendAsync(
            reference,
            token => httpClient.GetAsync($"/charges/{reference}", token),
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
            var charge = JsonSerializer.Deserialize<ChargeResponse>(body);

            return new GatewayWebhook(IsAuthentic: true, charge?.Reference ?? Guid.Empty, ToResult(charge));
        }
        catch (JsonException)
        {
            return new GatewayWebhook(IsAuthentic: true);
        }
    }

    /// <returns>The result, or null when the answer is not definite.</returns>
    private static GatewayResult? ToResult(ChargeResponse? charge) => charge switch
    {
        { Status: "approved", Id: { Length: > 0 } id } => GatewayResult.Approved(id),
        { Status: "declined" } => GatewayResult.Declined(charge.Id, charge.FailureCode ?? "declined"),
        _ => null
    };

    // Anything other than a clear answer is Unknown: a timeout or an error does not mean the charge failed.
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
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>(cancellationToken);

                if (ToResult(charge) is { } result)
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

    private sealed record ChargeResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("reference")] Guid Reference,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("failure_code")] string? FailureCode);
}
