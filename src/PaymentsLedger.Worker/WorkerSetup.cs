using PaymentsLedger.Infrastructure;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Telemetry;
using PaymentsLedger.Worker.Charges;
using PaymentsLedger.Worker.Maintenance;
using PaymentsLedger.Worker.Messaging;
using PaymentsLedger.Worker.Monitoring;
using PaymentsLedger.Worker.Recovery;
using PaymentsLedger.Worker.Refunds;
using PaymentsLedger.Worker.Webhooks;

namespace PaymentsLedger.Worker;

public sealed class WorkerOptions
{
    public TimeSpan OutboxPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait before a failed message is tried again. It doubles each time, up to 30 seconds.</summary>
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan GatewayTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a payment or refund may stay in processing before the gateway is asked about it.</summary>
    public TimeSpan FirstCheckDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The wait doubles after each check without an answer, up to this limit.</summary>
    public TimeSpan MaxCheckDelay { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan WebhookPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a merchant has to answer.</summary>
    public TimeSpan WebhookTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the database is read for the metrics about what is waiting.</summary>
    public TimeSpan MetricsInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the whole ledger is read to check that every journal balances.</summary>
    public TimeSpan LedgerCheckInterval { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan KeyCleanupInterval { get; init; } = TimeSpan.FromHours(1);
}

public static class WorkerSetup
{
    public static IServiceCollection AddWorker(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        configuration.GetRequiredSetting(FakeGatewaySetup.BaseUrlSetting);

        var options = configuration.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions();

        services.AddTelemetry(configuration, "payments-ledger-worker");
        services.AddInfrastructure(configuration);
        services.AddSingleton(options);
        services.AddFakeGateway(configuration, options.GatewayTimeout);
        services.AddScoped<ChargeProcessor>();
        services.AddScoped<RefundProcessor>();
        services.AddHostedService<OutboxPublisher>();
        services.AddHostedService<ChargeConsumer>();
        services.AddHostedService<RefundConsumer>();
        services.AddSingleton<RecoverySweep>();
        services.AddHostedService(provider => provider.GetRequiredService<RecoverySweep>());
        services.AddWebhooks(configuration, environment, options);
        services.AddHostedService<IdempotencyKeyCleanup>();
        services.AddSingleton<StateMonitor>();
        services.AddHostedService(provider => provider.GetRequiredService<StateMonitor>());

        return services;
    }
}
