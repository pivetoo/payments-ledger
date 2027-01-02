using PaymentsLedger.Infrastructure.Gateways;
using PaymentsLedger.Infrastructure.Webhooks;

namespace PaymentsLedger.Worker.Webhooks;

/// <param name="AllowLocalTargets">Accepts plain HTTP and internal addresses, for local development only.</param>
public sealed record WebhookTargets(bool AllowLocalTargets);

public static class WebhookSetup
{
    public static void AddWebhooks(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment,
        WorkerOptions options)
    {
        // Created here so that the worker does not start with a key that is missing or not valid.
        services.AddSingleton(new SecretProtector(configuration.GetRequiredSetting(SecretProtector.KeySetting)));
        services.AddSingleton(new WebhookTargets(environment.IsDevelopment()));
        services.AddHttpClient(WebhookSender.ClientName, client =>
            {
                client.Timeout = options.WebhookTimeout;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("PaymentsLedger-Webhooks/1.0");
            })
            .ConfigurePrimaryHttpMessageHandler(() => CreateHandler(environment.IsDevelopment()))
            // The default logs include the URL, where a merchant may have put a token.
            .RemoveAllLoggers();
        services.AddSingleton<WebhookSender>();
        services.AddScoped<WebhookPlanner>();
        services.AddHostedService<WebhookConsumer>();
        services.AddSingleton<WebhookDispatcher>();
        services.AddHostedService(provider => provider.GetRequiredService<WebhookDispatcher>());
    }

    public static SocketsHttpHandler CreateHandler(bool allowInternalAddresses) => new()
    {
        // Following a redirect would send a signed event to an address that was never registered.
        AllowAutoRedirect = false,
        UseCookies = false,
        // A proxy would open the connection itself, without the check below.
        UseProxy = false,
        // Internal trace ids are not for merchants. This also keeps the address, which may contain a token, out of
        // the traces.
        ActivityHeadersPropagator = null,
        ConnectCallback = allowInternalAddresses ? null : PublicAddress.ConnectAsync
    };
}
