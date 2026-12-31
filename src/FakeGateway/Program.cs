using System.Text.Json;

namespace FakeGateway;

/// <summary>Pretends to be a payment gateway. No real money is involved and charges are kept in memory.</summary>
public sealed class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHealthChecks();
        builder.Services.AddSingleton<ChargeStore>();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();

        app.MapHealthChecks("/health/live");

        app.MapPost("/charges", (ChargeRequest request, ChargeStore store) =>
            store.GetOrCreate(request) is { } charge
                ? Results.Ok(charge)
                : Results.Problem("This reference was already used for a different charge.", statusCode: 409));

        app.MapGet("/charges/{reference:guid}", (Guid reference, ChargeStore store) =>
            store.Find(reference) is { } charge ? Results.Ok(charge) : Results.NotFound());

        // For tests and demonstrations: how many charges each reference really produced.
        app.MapGet("/stats/charges", (ChargeStore store) => store.CountByReference());

        app.Run();
    }
}
