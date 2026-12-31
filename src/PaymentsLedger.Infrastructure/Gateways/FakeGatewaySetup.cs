using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Infrastructure.Gateways;

public static class FakeGatewaySetup
{
    public const string BaseUrlSetting = "Gateway:BaseUrl";
    public const string WebhookSecretSetting = "Gateway:WebhookSecret";

    /// <summary>
    /// Registers the gateway. The worker needs the address and the API needs the webhook secret, so each one
    /// checks its own setting with <see cref="GetRequiredSetting"/>.
    /// </summary>
    public static IServiceCollection AddFakeGateway(
        this IServiceCollection services, IConfiguration configuration, TimeSpan timeout)
    {
        services.AddSingleton(new FakeGatewayOptions(configuration[WebhookSecretSetting]));
        services.AddHttpClient<IPaymentGateway, FakeGatewayClient>(client =>
        {
            if (configuration[BaseUrlSetting] is { Length: > 0 } baseUrl)
            {
                client.BaseAddress = new Uri(baseUrl);
            }

            client.Timeout = timeout;
        });

        return services;
    }

    public static string GetRequiredSetting(this IConfiguration configuration, string name) =>
        configuration[name] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Setting '{name}' is required.");
}

public sealed record FakeGatewayOptions(string? WebhookSecret);
