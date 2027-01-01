using System.Net.Http.Headers;
using System.Text;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Webhooks;

namespace PaymentsLedger.Worker.Webhooks;

/// <summary>Signs one delivery and sends it.</summary>
public sealed class WebhookSender(
    IHttpClientFactory clients, SecretProtector protector, WebhookTargets targets, TimeProvider timeProvider,
    ILogger<WebhookSender> logger)
{
    public const string ClientName = "webhooks";

    /// <returns>The HTTP status, or null if there was no answer.</returns>
    public async Task<int?> SendAsync(WebhookDelivery delivery, CancellationToken cancellationToken)
    {
        // Outside the block below: a secret that cannot be read is our problem and must not count as an attempt.
        var secret = protector.Decrypt(delivery.Endpoint.SecretEncrypted, delivery.EndpointId);

        try
        {
            if (!WebhookEndpoint.IsValidUrl(delivery.Endpoint.Url, targets.AllowLocalTargets))
            {
                logger.LogWarning("Endpoint {EndpointId} has an address that is not allowed", delivery.EndpointId);
                return null;
            }

            var body = Encoding.UTF8.GetBytes(delivery.Payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Endpoint.Url)
            {
                Content = new ByteArrayContent(body)
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/json", "utf-8") }
                }
            };
            request.Headers.TryAddWithoutValidation(
                "Webhook-Signature", WebhookSignature.Create(body, secret, timeProvider.GetUtcNow()));

            // Only the status matters, so the body of the answer is never read.
            using var response = await clients.CreateClient(ClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            return (int)response.StatusCode;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever went wrong depends on the merchant's address, so it counts as an attempt.
            logger.LogWarning(
                "Delivery {DeliveryId} got no answer: {Reason}", delivery.Id,
                (exception.InnerException ?? exception).GetType().Name);
            return null;
        }
    }
}
