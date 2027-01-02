using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace FakeGateway;

/// <summary>Tells the API about final charges and refunds, with a signed request. Does nothing when no URL is configured.</summary>
public sealed class Notifications(
    IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<Notifications> logger)
    : BackgroundService
{
    private const int MaxAttempts = 5;

    private readonly Channel<(Operation Operation, ActivityContext Trace)> _queue =
        Channel.CreateUnbounded<(Operation, ActivityContext)>();

    internal static readonly ActivitySource ActivitySource = new("FakeGateway");

    public void Send(Operation operation) =>
        _queue.Writer.TryWrite((operation, Activity.Current?.Context ?? default));

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var url = configuration["Webhook:Url"];
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.CompletedTask;
        }

        var secret = configuration["Webhook:Secret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("Setting 'Webhook:Secret' is required when 'Webhook:Url' is set.");
        }

        return Parallel.ForEachAsync(
            _queue.Reader.ReadAllAsync(stoppingToken), stoppingToken,
            async (item, cancellationToken) =>
            {
                // The request that caused the notification is usually over by now, but it is the same trace.
                using var activity = ActivitySource.StartActivity("notify", ActivityKind.Internal, item.Trace);
                await DeliverAsync(url, secret, item.Operation, cancellationToken);
            });
    }

    private async Task DeliverAsync(string url, string secret, Operation operation, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(operation, JsonSerializerOptions);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var client = httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("Gateway-Signature", Sign(body, secret));
                using var response = await client.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                logger.LogWarning("Notification of {Operation} was answered {Status}", operation.Id, (int)response.StatusCode);
            }
            catch (Exception exception) when (
                exception is HttpRequestException
                || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                logger.LogWarning(exception, "Notification of {Operation} failed", operation.Id);
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
        }
    }

    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static string Sign(string body, string secret)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));

        return $"t={timestamp},v1={Convert.ToHexStringLower(hash)}";
    }
}
