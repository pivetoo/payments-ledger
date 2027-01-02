using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Worker.Recovery;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>API, gateway and worker talk over real ports, so that trace headers travel as they do in production.</summary>
public sealed class TracingTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private const string OperationId = "payments_ledger.operation.id";

    private readonly SpanRecorder _spans = new();

    [Fact]
    public async Task One_trace_follows_a_payment_through_every_service()
    {
        await using var services = await StartAsync();
        using var client = await CreateApiClientAsync(services.Api);

        var paymentId = await PostPaymentAsync(client, "tok_success");
        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        // They end in any order: the broker may deliver a message before it confirms the publication.
        await WaitForSpansAsync(
            IsNotification, IsConsumer("payments.charge"), IsConsumer("payments.webhook"),
            span => span.DisplayName == "publish payment.succeeded");

        var request = Assert.Single(_spans.Ended, span => IsServer(span, "POST", "/v1/payments/"));
        var trace = _spans.Ended.Where(span => span.TraceId == request.TraceId).ToArray();
        var published = Assert.Single(trace, span => span.DisplayName == "publish payment.created");
        var consumed = Assert.Single(trace, IsConsumer("payments.charge"));
        var call = Assert.Single(trace, span => span.Kind == ActivityKind.Client && Tag(span, "url.full").EndsWith("/charges"));
        var gateway = Assert.Single(trace, span => IsServer(span, "POST", "/charges"));
        Assert.Equal(request.SpanId, published.ParentSpanId);
        Assert.Equal(published.SpanId, consumed.ParentSpanId);
        Assert.Equal(consumed.SpanId, call.ParentSpanId);
        Assert.Equal(call.SpanId, gateway.ParentSpanId);
        Assert.Equal(paymentId.ToString(), Tag(consumed, OperationId));
        Assert.Single(trace, IsNotification);
        Assert.Single(trace, span => span.DisplayName == "publish payment.succeeded");
        Assert.Single(trace, IsConsumer("payments.webhook"));
        Assert.Contains(trace, span => span.Source.Name == "Npgsql" && span.ParentSpanId == consumed.SpanId);
    }

    [Fact]
    public async Task A_caller_cannot_switch_the_trace_off()
    {
        await using var services = await StartAsync();
        using var authorized = await CreateApiClientAsync(services.Api);
        // Without a propagator, the client does not replace the header with one of its own.
        using var client = new HttpClient(new SocketsHttpHandler { ActivityHeadersPropagator = null })
        {
            BaseAddress = new Uri(GetAddress(services.Api))
        };
        client.DefaultRequestHeaders.Authorization = authorized.DefaultRequestHeaders.Authorization;
        // The last part says that the merchant does not record this trace.
        client.DefaultRequestHeaders.Add("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00");

        await PostPaymentAsync(client, "tok_success");

        await WaitForSpansAsync(
            span => IsServer(span, "POST", "/v1/payments/"), IsConsumer("payments.charge"),
            span => IsServer(span, "POST", "/charges"));
    }

    [Fact]
    public async Task Traces_contain_no_secrets()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var services = await StartAsync();
        using var client = await CreateApiClientAsync(services.Api);
        using var endpoint = await client.PostAsJsonAsync(
            "/v1/webhook-endpoints", new { url = $"{receiver.BaseUrl}/path-secret?key=query-secret" }, CancellationToken);
        var webhookSecret = (await endpoint.Content.ReadFromJsonAsync<JsonElement>(CancellationToken))
            .GetProperty("secret").GetString()!;

        // A client that puts a token in the address by mistake.
        using var mistake = await client.GetAsync("/v1/payments?access_token=mistake-secret", CancellationToken);
        await PostPaymentAsync(client, "tok_success");
        await WaitUntilAsync(() => Task.FromResult(!receiver.Received.IsEmpty), "the webhook");
        await WaitForSpansAsync(IsNotification, IsConsumer("payments.charge"), IsConsumer("payments.webhook"));

        // The merchant's server runs in this process too, but its own view of the request is not ours.
        var merchantPort = new Uri(receiver.BaseUrl).Port.ToString();
        var everything = string.Join('\n', _spans.Ended
            .Where(span => span.Kind != ActivityKind.Server || Tag(span, "server.port") != merchantPort)
            .Select(Describe));
        Assert.Contains("/connect/token", everything);
        Assert.Contains("INSERT INTO webhook_deliveries", everything);
        Assert.All(
            new[]
            {
                "tok_success", "test-secret", "path-secret", "query-secret", "mistake-secret", webhookSecret,
                client.DefaultRequestHeaders.Authorization!.Parameter!, ApiFactory.GatewayWebhookSecret,
                ApiFactory.WebhookEncryptionKey, "Password=", new Uri(RabbitMqUri).UserInfo
            },
            secret => Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("traceparent", receiver.Received.First().Headers, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_message_that_fails_is_marked_in_the_trace()
    {
        await using var services = await StartAsync();
        var (paymentId, _) = await CreatePaymentAsync();
        await MakePostingFailAsync(paymentId);

        await WaitForSpansAsync(span =>
            IsConsumer("payments.charge")(span) && span.Status == ActivityStatusCode.Error);

        var failed = _spans.Ended.First(span => IsConsumer("payments.charge")(span));
        Assert.Equal("Microsoft.EntityFrameworkCore.DbUpdateException", Tag(failed, "error.type"));
    }

    [Fact]
    public async Task A_recovery_check_has_its_own_trace_with_the_payment_id()
    {
        await using var services = await StartAsync(new Dictionary<string, string?>
        {
            ["Worker:GatewayTimeout"] = "00:00:00.500",
            ["Worker:FirstCheckDelay"] = "00:00:00.700",
            ["Worker:SweepInterval"] = "00:00:00.200"
        });

        var (paymentId, _) = await CreatePaymentAsync("tok_timeout");
        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        await WaitForSpansAsync(IsCheck);

        var check = _spans.Ended.Last(IsCheck);
        Assert.Equal(paymentId.ToString(), Tag(check, OperationId));
        Assert.Equal(default, check.ParentSpanId);
        Assert.Contains(_spans.Ended, span =>
            span.TraceId == check.TraceId && IsServer(span, "GET", "/operations/{reference:guid}"));
    }

    [Fact]
    public async Task Idle_services_and_health_checks_create_no_spans()
    {
        await using var services = await StartAsync(new Dictionary<string, string?>
        {
            ["Worker:SweepInterval"] = "00:00:00.100",
            ["Worker:MetricsInterval"] = "00:00:00.100"
        });
        using var client = services.Api.CreateClient();
        await WaitUntilAsync(async () => await QueuesExistAsync(), "the consumers");

        using var health = await client.GetAsync("/health/ready", CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

        // Other tests run at the same time in this process, so only what belongs to these services counts.
        Assert.Empty(_spans.Ended.Where(span =>
            span.Source.Name == "PaymentsLedger"
            || (span.Kind == ActivityKind.Server && Tag(span, "url.path").StartsWith("/health")) || IsIdleQuery(span))
            .Select(Describe));
    }

    [Fact]
    public async Task Payments_are_processed_while_the_collector_is_down()
    {
        const string setting = "OTEL_EXPORTER_OTLP_ENDPOINT";
        const string closedPort = "http://127.0.0.1:1";
        var worker = await StartWorkerAsync(new Dictionary<string, string?> { [setting] = closedPort });
        await using var api = await CreateApiAsync(new Dictionary<string, string> { [setting] = closedPort });
        using var client = await CreateApiClientAsync(api);
        // Logs may contain anything, so they stay here.
        Assert.Null(worker.Services.GetService<LoggerProvider>());
        Assert.Null(api.Services.GetService<LoggerProvider>());

        var paymentId = await PostPaymentAsync(client, "tok_success");
        await WaitForStatusAsync(paymentId, PaymentStatus.Succeeded);
        var stopping = Stopwatch.StartNew();
        await worker.StopAsync(CancellationToken);
        worker.Dispose();

        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(15), $"Stopping took {stopping.Elapsed}.");
    }

    private Task WaitForSpansAsync(params Predicate<Activity>[] expected) => WaitUntilAsync(
        () => Task.FromResult(expected.All(match => _spans.Ended.Any(span => match(span)))), "the spans");

    private static string Tag(Activity span, string name) => span.GetTagItem(name)?.ToString() ?? "";

    private static bool IsServer(Activity span, string method, string route) =>
        span.Kind == ActivityKind.Server && Tag(span, "http.request.method") == method && Tag(span, "http.route") == route;

    private static bool IsNotification(Activity span) => IsServer(span, "POST", "/v1/gateway-webhooks/{provider}");

    private static bool IsCheck(Activity span) => span.DisplayName == "check payment";

    private static Predicate<Activity> IsConsumer(string queue) =>
        span => span.Kind == ActivityKind.Consumer && span.DisplayName == $"process {queue}";

    private static bool IsIdleQuery(Activity span) =>
        span.Source.Name == "Npgsql" && span.Parent is null && span.ParentSpanId == default;

    private static string Describe(Activity span) => string.Join(
        ' ',
        [
            span.DisplayName, span.StatusDescription, span.TraceStateString,
            .. span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"),
            .. span.Baggage.Select(item => $"{item.Key}={item.Value}"),
            .. span.Events.SelectMany(item => item.Tags.Select(tag => $"{item.Name} {tag.Key}={tag.Value}"))
        ]);

    private async Task<bool> QueuesExistAsync()
    {
        try
        {
            return await CountMessagesAsync("payments.webhook") == 0;
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            return false;
        }
    }

    private static async Task<Guid> PostPaymentAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/payments")
        {
            Content = JsonContent.Create(new
            {
                amount = 10_000,
                currency = "BRL",
                payment_token = token,
                reference = "order-1"
            })
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("id").GetGuid();
    }

    private async Task<Services> StartAsync(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var api = await CreateApiAsync(configure: Record, useRealPort: true);
        var gateway = new WebApplicationFactory<FakeGateway.Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Webhook:Url", $"{GetAddress(api)}/v1/gateway-webhooks/fake")
            .UseSetting("Webhook:Secret", ApiFactory.GatewayWebhookSecret)
            .ConfigureServices(Record));
        gateway.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        gateway.StartServer();
        var worker = BuildWorker(
            new Dictionary<string, string?>(settings ?? new Dictionary<string, string?>())
            {
                ["Gateway:BaseUrl"] = GetAddress(gateway)
            },
            services =>
            {
                Record(services);
                services.ConfigureHttpClientDefaults(
                    client => client.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler()));
            });
        await worker.StartAsync(CancellationToken);

        return new Services(api, gateway);
    }

    private void Record(IServiceCollection services) =>
        services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(_ => new SpanForwarder(_spans)));

    private static string GetAddress<TProgram>(WebApplicationFactory<TProgram> factory) where TProgram : class =>
        factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    private sealed record Services(ApiFactory Api, WebApplicationFactory<FakeGateway.Program> Gateway) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await Api.DisposeAsync();
        }
    }

    /// <summary>All providers in this process see the same spans, so each one is kept once.</summary>
    private sealed class SpanRecorder
    {
        private readonly ConcurrentDictionary<ActivitySpanId, Activity> _ended = new();

        public IEnumerable<Activity> Ended => _ended.Values;

        public void Add(Activity span) => _ended.TryAdd(span.SpanId, span);
    }

    private sealed class SpanForwarder(SpanRecorder recorder) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => recorder.Add(data);
    }
}
