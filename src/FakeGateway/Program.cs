using System.Text.Json;

namespace FakeGateway;

/// <summary>Pretends to be a payment gateway. No real money is involved and charges are kept in memory.</summary>
public sealed class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHealthChecks();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<ChargeStore>();
        builder.Services.AddSingleton<Notifications>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Notifications>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();
        var slowResponseDelay = app.Configuration.GetValue("SlowResponseDelay", TimeSpan.FromSeconds(3));

        app.MapHealthChecks("/health/live");

        app.MapPost("/charges", async (
            ChargeRequest request, ChargeStore store, Notifications notifications, CancellationToken aborted) =>
        {
            if (request.PaymentToken == Tokens.Slow)
            {
                await Task.Delay(slowResponseDelay, aborted);
            }

            if (request.PaymentToken == Tokens.Error && store.CountAttempt(request.Reference) <= Tokens.ErrorsBeforeSuccess)
            {
                return Results.Problem("Simulated failure. Nothing was charged.");
            }

            var (charge, created) = store.GetOrCreate(request);

            if (charge is null)
            {
                return Results.Problem("This reference was already used for a different charge.", statusCode: 409);
            }

            if (request.PaymentToken == Tokens.Timeout)
            {
                // The charge exists, but the caller never finds out from this request or from a notification.
                await Task.Delay(Timeout.InfiniteTimeSpan, aborted);
            }

            if (created)
            {
                notifications.Send(charge);
                if (request.PaymentToken == Tokens.DuplicateWebhook)
                {
                    notifications.Send(charge);
                }
            }

            return Results.Ok(charge);
        });

        app.MapGet("/charges/{reference:guid}", (Guid reference, ChargeStore store) =>
            store.Find(reference) is { } charge ? Results.Ok(charge) : Results.NotFound());

        // For tests and demonstrations: how many charges each reference really produced.
        app.MapGet("/stats/charges", (ChargeStore store) => store.CountByReference());

        app.Run();
    }
}

/// <summary>The payment token chooses how the gateway behaves.</summary>
internal static class Tokens
{
    public const string Success = "tok_success";
    public const string Declined = "tok_declined";
    public const string Slow = "tok_slow";
    public const string Timeout = "tok_timeout";
    public const string Error = "tok_error";
    public const string DuplicateWebhook = "tok_duplicate_webhook";

    public const int ErrorsBeforeSuccess = 2;
}
