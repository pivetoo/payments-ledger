using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.Api.Gateways;

public static class GatewayWebhookEndpoints
{
    private const int MaxBodySize = 16 * 1024;

    public static void MapGatewayWebhooks(this WebApplication app)
    {
        app.Configuration.GetRequiredSetting(FakeGatewaySetup.WebhookSecretSetting);

        // Anonymous because the gateway has no access token: the signature proves who sent the notification.
        app.MapPost("/v1/gateway-webhooks/{provider}", ReceiveAsync)
            .AllowAnonymous()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodySize))
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ReceiveAsync(
        string provider, HttpRequest request, IPaymentGateway gateway, PaymentsDbContext context,
        PaymentResults payments, RefundResults refunds, CancellationToken cancellationToken)
    {
        if (provider != FakeGatewayClient.Provider)
        {
            return Results.NotFound();
        }

        // The signature covers the exact bytes received, so they are read before any parsing.
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, cancellationToken);
        var signature = request.Headers["Gateway-Signature"].ToString();
        var webhook = gateway.ReadWebhook(signature, body.ToArray());

        if (!webhook.IsAuthentic)
        {
            return Results.Problem("The signature is not valid.", statusCode: StatusCodes.Status401Unauthorized);
        }

        if (webhook.Result is null)
        {
            return Results.Problem("The body cannot be read.", statusCode: StatusCodes.Status400BadRequest);
        }

        Activity.Current?.SetTag(Tracing.OperationId, webhook.Reference.ToString());

        try
        {
            if (await context.Payments.AnyAsync(
                payment => payment.Id == webhook.Reference && payment.Provider == provider, cancellationToken))
            {
                await payments.RecordAsync(webhook.Reference, webhook.Result, cancellationToken);
            }
            else if (await context.Refunds.AnyAsync(
                refund => refund.Id == webhook.Reference && refund.Payment.Provider == provider, cancellationToken))
            {
                await refunds.RecordAsync(webhook.Reference, webhook.Result, cancellationToken);
            }
            else
            {
                return Results.NotFound();
            }
        }
        catch (InvalidStatusTransitionException)
        {
            return Results.Problem(
                "This reference has not been submitted to the gateway.", statusCode: StatusCodes.Status409Conflict);
        }

        return Results.NoContent();
    }
}
