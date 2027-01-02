using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using PaymentsLedger.Infrastructure.Health;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;
using RabbitMQ.Client;

namespace PaymentsLedger.Infrastructure;

public static class DependencyInjection
{
    public const string ReadinessTag = "ready";

    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(3);

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var postgres = GetRequiredConnectionString(configuration, "Postgres");
        var rabbitMq = GetRequiredConnectionString(configuration, "RabbitMq");

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => NpgsqlDataSource.Create(postgres));
        services.AddSingleton<IConnectionFactory>(new ConnectionFactory
        {
            Uri = new Uri(rabbitMq),
            // The worker rebuilds its connections itself, so there is a single recovery path.
            AutomaticRecoveryEnabled = false
        });

        services.AddDbContext<PaymentsDbContext>((provider, options) =>
        {
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>());
            PaymentsDbContext.ConfigureModel(options);
        });
        services.AddMetrics();
        services.AddSingleton<PaymentMetrics>();
        services.AddScoped<LedgerWriter>();
        services.AddScoped<LedgerBalances>();
        services.AddScoped<LedgerReader>();
        services.AddScoped<PaymentResults>();
        services.AddScoped<RefundResults>();

        services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", tags: [ReadinessTag], timeout: HealthCheckTimeout)
            // Only degraded: without RabbitMQ the API still accepts payments, and their events wait in the outbox.
            .AddCheck<RabbitMqHealthCheck>(
                "rabbitmq", HealthStatus.Degraded, tags: [ReadinessTag], timeout: HealthCheckTimeout);

        return services;
    }

    public static async Task MigrateDatabaseAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
    }

    private static string GetRequiredConnectionString(IConfiguration configuration, string name)
    {
        var value = configuration.GetConnectionString(name);

        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Setting 'ConnectionStrings:{name}' is required.")
            : value;
    }
}
