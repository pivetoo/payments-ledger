using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure;
using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Worker.Charges;
using PaymentsLedger.Worker.Maintenance;
using PaymentsLedger.Worker.Messaging;

namespace PaymentsLedger.Worker;

public sealed class WorkerOptions
{
    public TimeSpan OutboxPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait before a failed message is tried again. It doubles each time, up to 30 seconds.</summary>
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan GatewayTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a payment may stay in processing before the gateway is asked about it.</summary>
    public TimeSpan FirstCheckDelay { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan KeyCleanupInterval { get; init; } = TimeSpan.FromHours(1);
}

public static class WorkerSetup
{
    public static IServiceCollection AddWorker(this IServiceCollection services, IConfiguration configuration)
    {
        const string gatewaySetting = "Gateway:BaseUrl";
        var gatewayUrl = configuration[gatewaySetting];

        if (string.IsNullOrWhiteSpace(gatewayUrl))
        {
            throw new InvalidOperationException($"Setting '{gatewaySetting}' is required.");
        }

        var options = configuration.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions();

        services.AddInfrastructure(configuration);
        services.AddSingleton(options);
        services.AddHttpClient<IPaymentGateway, FakeGatewayClient>(client =>
        {
            client.BaseAddress = new Uri(gatewayUrl);
            client.Timeout = options.GatewayTimeout;
        });
        services.AddScoped<ChargeProcessor>();
        services.AddHostedService<OutboxPublisher>();
        services.AddHostedService<ChargeConsumer>();
        services.AddHostedService<IdempotencyKeyCleanup>();

        return services;
    }
}
