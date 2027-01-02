using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace PaymentsLedger.IntegrationTests;

public sealed class ApiFactory(
    string? postgres, string? rabbitMq, IReadOnlyDictionary<string, string>? settings = null,
    Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<Program>
{
    public const string GatewayWebhookSecret = "test-webhook-secret";

    /// <summary>32 bytes in base64.</summary>
    public static readonly string WebhookEncryptionKey = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)i).ToArray());

    // Creating an RSA key takes seconds, so all tests share one. Set it to empty to test without a key.
    private static readonly Lazy<string> SigningKey = new(() =>
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Auth:SigningKeyPem", SigningKey.Value);
        builder.UseSetting("Gateway:WebhookSecret", GatewayWebhookSecret);
        builder.UseSetting("Webhooks:EncryptionKey", WebhookEncryptionKey);
        builder.UseSetting("ConnectionStrings:Postgres", postgres);
        builder.UseSetting("ConnectionStrings:RabbitMq", rabbitMq);

        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services => configure?.Invoke(services));
    }
}
