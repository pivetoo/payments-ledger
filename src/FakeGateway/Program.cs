using System.Text.Json;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace FakeGateway;

/// <summary>Pretends to be a payment gateway. No real money is involved and everything is kept in memory.</summary>
public sealed class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("fake-gateway"))
            .WithTracing(tracing => tracing
                .AddSource(Notifications.ActivitySource.Name)
                .AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation());

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.WithTracing(tracing => tracing.AddOtlpExporter());
        }

        builder.Services.AddHealthChecks();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<OperationStore>();
        builder.Services.AddSingleton<Notifications>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Notifications>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();
        var slowResponseDelay = app.Configuration.GetValue("SlowResponseDelay", TimeSpan.FromSeconds(3));

        app.MapHealthChecks("/health/live");

        app.MapPost("/charges", (
            ChargeRequest request, OperationStore store, Notifications notifications, CancellationToken aborted) =>
            SubmitAsync(
                request.PaymentToken, request.Reference, () => store.GetOrCharge(request), store, notifications,
                aborted));

        app.MapPost("/refunds", (
            RefundRequest request, OperationStore store, Notifications notifications, CancellationToken aborted) =>
            SubmitAsync(
                store.FindToken(request.ChargeId), request.Reference, () => store.GetOrRefund(request), store,
                notifications, aborted));

        app.MapGet("/operations/{reference:guid}", (Guid reference, OperationStore store) =>
            store.Find(reference) is { } operation ? Results.Ok(operation) : Results.NotFound());

        // For tests and demonstrations: how many charges and refunds each reference really produced.
        app.MapGet("/stats/charges", (OperationStore store) => store.CountByReference<ChargeRequest>());
        app.MapGet("/stats/refunds", (OperationStore store) => store.CountByReference<RefundRequest>());

        app.MapGet("/settlements", (OperationStore store, DateOnly? date, bool discrepancies = false) =>
            Results.Text(SettlementFile.Write(store.GetApproved(date), discrepancies), "text/csv"));

        app.Run();

        async Task<IResult> SubmitAsync(
            string? token, Guid reference, Func<(Operation? Operation, bool Created)> getOrCreate,
            OperationStore store, Notifications notifications, CancellationToken aborted)
        {
            if (token == Tokens.Slow)
            {
                await Task.Delay(slowResponseDelay, aborted);
            }

            if (token == Tokens.Error && store.CountAttempt(reference) <= Tokens.ErrorsBeforeSuccess)
            {
                return Results.Problem("Simulated failure. Nothing happened.");
            }

            var (operation, created) = getOrCreate();

            if (operation is null)
            {
                return Results.Problem("This reference was already used for a different request.", statusCode: 409);
            }

            if (token == Tokens.Timeout)
            {
                // It happened, but the caller never finds out from this request or from a notification.
                await Task.Delay(Timeout.InfiniteTimeSpan, aborted);
            }

            if (created)
            {
                notifications.Send(operation);
                if (token == Tokens.DuplicateWebhook)
                {
                    notifications.Send(operation);
                }
            }

            return Results.Ok(operation);
        }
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
