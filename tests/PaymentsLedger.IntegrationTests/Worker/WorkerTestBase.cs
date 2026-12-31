using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker;
using PaymentsLedger.Worker.Charges;

namespace PaymentsLedger.IntegrationTests.Worker;

[Collection(WorkerCollection.Name)]
[Trait("Requires", "Docker")]
public abstract class WorkerTestBase(PostgresFixture postgres, RabbitMqFixture rabbitMq) : IAsyncLifetime
{
    private readonly NotificationTraffic _notifications = new();
    private WebApplicationFactory<FakeGateway.Program> _gateway = null!;
    private readonly List<IHost> _workers = [];

    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    protected string ConnectionString { get; private set; } = null!;

    protected string RabbitMqUri { get; private set; } = null!;

    protected Guid MerchantId { get; } = Guid.CreateVersion7();

    /// <summary>Every HTTP request the worker sent to the gateway, such as "POST /charges".</summary>
    protected GatewayTraffic Gateway { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        ConnectionString = await postgres.CreateDatabaseAsync();
        RabbitMqUri = await rabbitMq.CreateVirtualHostAsync();
        _gateway = new WebApplicationFactory<FakeGateway.Program>().WithWebHostBuilder(builder => builder
            .UseSetting("SlowResponseDelay", "00:00:00.500")
            .UseSetting("Webhook:Url", "http://api/v1/gateway-webhooks/fake")
            .UseSetting("Webhook:Secret", ApiFactory.GatewayWebhookSecret)
            .ConfigureServices(services => services.ConfigureHttpClientDefaults(
                client => client.ConfigurePrimaryHttpMessageHandler(() => _notifications))));
        Gateway = new GatewayTraffic(_gateway.Server.CreateHandler());

        await using var context = CreateContext();
        context.Merchants.Add(new Merchant(MerchantId, "Acme", feeBps: 400));
        await context.SaveChangesAsync(CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }

        await _gateway.DisposeAsync();
    }

    /// <summary>The API's answers to the gateway's notifications, which are lost unless an API is connected.</summary>
    protected int[] Notifications => [.. _notifications.Answers];

    protected void SendNotificationsTo(ApiFactory api, bool firstTimesOut = false)
    {
        _notifications.TimeOutNext = firstTimesOut;
        _notifications.Api = new HttpMessageInvoker(api.Server.CreateHandler());
    }

    protected PaymentsDbContext CreateContext() => PostgresFixture.CreateContext(ConnectionString);

    /// <summary>Builds the worker with its real services. Only the network path to the gateway is replaced.</summary>
    protected IHost BuildWorker(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = ConnectionString,
            ["ConnectionStrings:RabbitMq"] = RabbitMqUri,
            ["Gateway:BaseUrl"] = "http://gateway",
            ["Worker:OutboxPollInterval"] = "00:00:00.050",
            ["Worker:ReconnectDelay"] = "00:00:00.200",
            ["Worker:FirstRetryDelay"] = "00:00:00.100"
        });
        builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());
        builder.Services.AddWorker(builder.Configuration);
        builder.Services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => Gateway));

        configure?.Invoke(builder.Services);

        var worker = builder.Build();
        _workers.Add(worker);
        return worker;
    }

    protected async Task<IHost> StartWorkerAsync(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var worker = BuildWorker(settings);
        await worker.StartAsync(CancellationToken);
        return worker;
    }

    /// <summary>Stores a payment and its event the same way the API does.</summary>
    protected async Task<(Guid PaymentId, Guid MessageId)> CreatePaymentAsync(string token = "tok_success")
    {
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(CancellationToken);
        var payment = Payment.Create(
            merchant, 10_000, Currency.BRL, "order-1", token, "fake", DateTimeOffset.UtcNow);
        var message = OutboxMessage.For(PaymentEvent.Created(payment), DateTimeOffset.UtcNow);
        context.AddRange(payment, message);
        await context.SaveChangesAsync(CancellationToken);

        return (payment.Id, message.Id);
    }

    protected async Task<Payment> GetPaymentAsync(Guid id)
    {
        await using var context = CreateContext();
        return await context.Payments.AsNoTracking().SingleAsync(payment => payment.Id == id, CancellationToken);
    }

    /// <summary>Occupies the journal of a payment, so posting it violates the unique constraint every time.</summary>
    protected async Task MakePostingFailAsync(Guid paymentId)
    {
        await using var context = CreateContext();
        await new LedgerWriter(context).AddAsync(
            [LedgerJournals.PaymentSucceeded(paymentId, MerchantId, 1, 0, Currency.USD, DateTimeOffset.UtcNow)],
            CancellationToken);
        await context.SaveChangesAsync(CancellationToken);
    }

    protected Task WaitForStatusAsync(Guid paymentId, PaymentStatus status) => WaitUntilAsync(
        async () => (await GetPaymentAsync(paymentId)).Status == status, $"payment {status}");

    protected static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(30), $"Timed out waiting for: {description}.");
            await Task.Delay(50, CancellationToken);
        }
    }

    protected async Task AssertPostedOnceAsync(Guid paymentId)
    {
        await using var context = CreateContext();
        Assert.Equal(1, await context.LedgerJournals.CountAsync(row => row.SourceId == paymentId, CancellationToken));
        Assert.Equal(9_600, await new LedgerBalances(context)
            .GetAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL), CancellationToken));
    }

    protected static async Task ProcessAsync(IHost worker, Guid messageId, Guid paymentId)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ChargeProcessor>()
            .ProcessAsync(messageId, paymentId, CancellationToken);
    }

    /// <summary>How many charges the gateway really made for each payment.</summary>
    protected async Task<Dictionary<Guid, int>?> GetGatewayChargesAsync()
    {
        using var client = _gateway.CreateClient();
        return await client.GetFromJsonAsync<Dictionary<Guid, int>>("/stats/charges", CancellationToken);
    }

    protected async Task<int> CountInboxAsync()
    {
        await using var context = CreateContext();
        return await context.InboxMessages.CountAsync(CancellationToken);
    }
}

/// <summary>Records the requests sent to the gateway and can interfere with them.</summary>
public sealed class GatewayTraffic(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly Lock _lock = new();
    private readonly List<string> _requests = [];

    /// <summary>Runs before the gateway receives the request.</summary>
    public Action? OnRequest { get; set; }

    /// <summary>Runs after the gateway has answered and can replace the answer.</summary>
    public Func<HttpResponseMessage, Task<HttpResponseMessage>>? OnResponse { get; set; }

    public string[] Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    public int Submissions => Requests.Count(request => request.StartsWith("POST", StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
        }

        OnRequest?.Invoke();
        var response = await base.SendAsync(request, cancellationToken);
        return OnResponse is null ? response : await OnResponse(response);
    }

    public static Task<HttpResponseMessage> ServerError(HttpResponseMessage _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
}

public sealed class NotificationTraffic : HttpMessageHandler
{
    public HttpMessageInvoker? Api { get; set; }

    public bool TimeOutNext { get; set; }

    public ConcurrentQueue<int> Answers { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Api is null)
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (TimeOutNext)
        {
            TimeOutNext = false;
            throw new TaskCanceledException("Simulated HttpClient timeout.");
        }

        var response = await Api.SendAsync(request, cancellationToken);
        Answers.Enqueue((int)response.StatusCode);
        return response;
    }
}
