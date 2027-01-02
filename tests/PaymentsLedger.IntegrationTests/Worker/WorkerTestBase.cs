using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Messaging;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Worker;
using PaymentsLedger.Worker.Charges;
using PaymentsLedger.Worker.Refunds;
using RabbitMQ.Client;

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

    public virtual async ValueTask InitializeAsync()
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

    public virtual async ValueTask DisposeAsync()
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

    protected int NotificationsReceived => Volatile.Read(ref _notifications.Received);

    protected void SendNotificationsTo(ApiFactory api, bool firstTimesOut = false)
    {
        _notifications.TimeOutNext = firstTimesOut;
        _notifications.Api = new HttpMessageInvoker(api.Server.CreateHandler());
    }

    protected PaymentsDbContext CreateContext() => PostgresFixture.CreateContext(ConnectionString);

    /// <summary>Builds the worker with its real services. Only the network path to the gateway is replaced.</summary>
    protected IHost BuildWorker(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null,
        string environment = "Development")
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = ConnectionString,
            ["ConnectionStrings:RabbitMq"] = RabbitMqUri,
            ["Gateway:BaseUrl"] = "http://gateway",
            ["Webhooks:EncryptionKey"] = ApiFactory.WebhookEncryptionKey,
            ["Worker:WebhookPollInterval"] = "00:00:00.050",
            ["Worker:OutboxPollInterval"] = "00:00:00.050",
            ["Worker:ReconnectDelay"] = "00:00:00.200",
            ["Worker:FirstRetryDelay"] = "00:00:00.100"
        });
        builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());
        builder.Services.AddWorker(builder.Configuration, builder.Environment);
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

    /// <summary>An API with the merchant Globex.</summary>
    /// <param name="useRealPort">Listens on the network, so that others can call it.</param>
    protected async Task<ApiFactory> CreateApiAsync(
        IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? configure = null,
        bool useRealPort = false)
    {
        var api = new ApiFactory(ConnectionString, RabbitMqUri, new Dictionary<string, string>(settings ?? new Dictionary<string, string>())
        {
            ["Seed:Merchants:0:Name"] = "Globex",
            ["Seed:Merchants:0:ClientId"] = "globex",
            ["Seed:Merchants:0:ClientSecret"] = "test-secret",
            ["Seed:Merchants:0:FeeBps"] = "400"
        }, configure);

        if (useRealPort)
        {
            api.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            api.StartServer();
        }

        await api.Services.SeedClientsAsync();
        return api;
    }

    protected static async Task<HttpClient> CreateApiClientAsync(ApiFactory api)
    {
        var client = api.CreateClient();
        using var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "globex",
                ["client_secret"] = "test-secret",
                ["scope"] = "payments:read payments:write"
            }), CancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", json.GetProperty("access_token").GetString());
        return client;
    }

    /// <summary>Stores a payment and its event the same way the API does.</summary>
    protected async Task<(Guid PaymentId, Guid MessageId)> CreatePaymentAsync(string token = "tok_success")
    {
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Id == MerchantId, CancellationToken);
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

    /// <summary>Creates a payment and charges it, so that it can be refunded.</summary>
    protected async Task<Guid> CreateSucceededPaymentAsync(string token = "tok_success")
    {
        var (paymentId, messageId) = await CreatePaymentAsync(token);
        await using (var context = CreateContext())
        {
            // Charged here and not by a worker that may be running in the test.
            await context.OutboxMessages.Where(row => row.Id == messageId).ExecuteDeleteAsync(CancellationToken);
        }

        var worker = BuildWorker(new Dictionary<string, string?>
        {
            ["Worker:GatewayTimeout"] = "00:00:01",
            ["Worker:FirstCheckDelay"] = "00:01:00"
        });
        for (var i = 0; i < 3 && (await GetPaymentAsync(paymentId)).Status != PaymentStatus.Succeeded; i++)
        {
            await ProcessAsync(worker, Guid.CreateVersion7(), paymentId);
        }

        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
        return paymentId;
    }

    /// <summary>Stores a refund and its event the same way the API does.</summary>
    protected async Task<(Guid RefundId, Guid MessageId)> CreateRefundAsync(Guid paymentId, long amount)
    {
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
        var payment = (await context.Payments
            .FromSql($"SELECT * FROM payments WHERE id = {paymentId} FOR UPDATE")
            .ToListAsync(CancellationToken)).Single();
        var refund = Refund.Create(payment, amount, DateTimeOffset.UtcNow);
        var message = OutboxMessage.For(PaymentEvent.Created(refund), DateTimeOffset.UtcNow);
        context.AddRange(refund, message);
        await context.SaveChangesAsync(CancellationToken);
        await transaction.CommitAsync(CancellationToken);

        return (refund.Id, message.Id);
    }

    protected async Task<Refund> GetRefundAsync(Guid id)
    {
        await using var context = CreateContext();
        return await context.Refunds.AsNoTracking().SingleAsync(refund => refund.Id == id, CancellationToken);
    }

    protected Task WaitForRefundAsync(Guid refundId, PaymentStatus status) => WaitUntilAsync(
        async () => (await GetRefundAsync(refundId)).Status == status, $"refund {status}");

    protected static async Task ProcessRefundAsync(IHost worker, Guid messageId, Guid refundId)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RefundProcessor>()
            .ProcessAsync(messageId, refundId, CancellationToken);
    }

    /// <summary>Checks a refund of 3,000 for a payment of 10,000 in the payment, the ledger and the gateway.</summary>
    protected async Task AssertRefundedOnceAsync(Guid paymentId, Guid refundId)
    {
        Assert.Equal(PaymentStatus.Succeeded, (await GetRefundAsync(refundId)).Status);
        var payment = await GetPaymentAsync(paymentId);
        Assert.Equal((3_000, 0), (payment.RefundedAmount, payment.RefundReservedAmount));
        await using var context = CreateContext();
        Assert.Equal(1, await context.LedgerJournals.CountAsync(row => row.SourceId == refundId, CancellationToken));
        Assert.Equal(6_600, await GetMerchantBalanceAsync());
        using var client = _gateway.CreateClient();
        Assert.Equal(
            new Dictionary<Guid, int> { [refundId] = 1 },
            await client.GetFromJsonAsync<Dictionary<Guid, int>>("/stats/refunds", CancellationToken));
    }

    protected async Task<long> GetMerchantBalanceAsync()
    {
        await using var context = CreateContext();
        return await new LedgerBalances(context)
            .GetAsync(AccountKey.ForMerchant(MerchantId, Currency.BRL), CancellationToken);
    }

    /// <summary>Refunds directly at the gateway, as someone could do on its website.</summary>
    protected async Task RefundOutsideTheApiAsync(Guid paymentId, long amount)
    {
        var payment = await GetPaymentAsync(paymentId);
        using var client = _gateway.CreateClient();
        using var response = await client.PostAsJsonAsync("/refunds", new
        {
            reference = Guid.NewGuid(),
            charge_id = payment.GatewayReference,
            amount,
            currency = "BRL"
        }, CancellationToken);
        response.EnsureSuccessStatusCode();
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

    protected async Task<string> GetSettlementFileAsync(string query = "")
    {
        using var client = _gateway.CreateClient();
        return await client.GetStringAsync($"/settlements{query}", CancellationToken);
    }

    protected Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(RabbitMqUri) }.CreateConnectionAsync(CancellationToken);

    protected async Task PublishAsync(string type, string messageId, string body)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(true, true), CancellationToken);
        await Topology.DeclareAsync(channel, CancellationToken);
        await channel.BasicPublishAsync(Topology.Exchange, type, mandatory: true,
            new BasicProperties { MessageId = messageId }, Encoding.UTF8.GetBytes(body), CancellationToken);
    }

    protected async Task<uint> CountMessagesAsync(string queue)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        return await channel.MessageCountAsync(queue, CancellationToken);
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

    /// <summary>Counts every notification, with or without an API connected.</summary>
    public int Received;

    public ConcurrentQueue<int> Answers { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Received);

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
