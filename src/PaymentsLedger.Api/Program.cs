using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using PaymentsLedger.Api;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Api.Gateways;
using PaymentsLedger.Api.Idempotency;
using PaymentsLedger.Api.Ledger;
using PaymentsLedger.Api.Payments;
using PaymentsLedger.Api.Refunds;
using PaymentsLedger.Api.Settlements;
using PaymentsLedger.Api.Webhooks;
using PaymentsLedger.Infrastructure;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Settlements;
using PaymentsLedger.Infrastructure.Telemetry;
using PaymentsLedger.Infrastructure.Webhooks;

var builder = WebApplication.CreateBuilder(args);

// The default request log includes the query string, where a client could have put a token by mistake.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

builder.Services.AddTelemetry(builder.Configuration, "payments-ledger-api")
    // The health checks run every few seconds and say nothing about payments.
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation(options =>
        options.Filter = context => !context.Request.Path.StartsWithSegments("/health")))
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation());
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddFakeGateway(builder.Configuration, TimeSpan.FromSeconds(10));
builder.Services.AddSecretProtector(builder.Configuration);
builder.Services.AddTokenAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddSettlements(builder.Configuration);
builder.Services.AddScoped<IdempotencyHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Strict on purpose: a typo or a repeated field in a payment must not be silently ignored.
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.PropertyNameCaseInsensitive = false;
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.AllowDuplicateProperties = false;
});

// Development would otherwise throw on malformed requests instead of answering 400.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

var app = builder.Build();

if (args is ["migrate"])
{
    await app.Services.MigrateDatabaseAsync();
    await app.Services.SeedClientsAsync();
    return;
}

app.UseExceptionHandler(new ExceptionHandlerOptions { StatusCodeSelector = RequestErrors.GetStatusCode });
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains(DependencyInjection.ReadinessTag)
}).AllowAnonymous();

app.MapOpenApi().AllowAnonymous();
app.MapTokenEndpoint();
app.MapPaymentEndpoints();
app.MapRefundEndpoints();
app.MapLedgerEndpoints();
app.MapSettlementEndpoints();
app.MapMerchantWebhooks();
app.MapGatewayWebhooks();

app.Run();
