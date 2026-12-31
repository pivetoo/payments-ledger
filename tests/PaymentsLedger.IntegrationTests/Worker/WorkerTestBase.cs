using System.Diagnostics;
using System.Net;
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

namespace PaymentsLedger.IntegrationTests.Worker;

[Collection(WorkerCollection.Name)]
[Trait("Requires", "Docker")]
public abstract class WorkerTestBase(PostgresFixture postgres, RabbitMqFixture rabbitMq) : IAsyncLifetime
{
    private readonly WebApplicationFactory<FakeGateway.Program> _gateway = new();
    private IHost? _worker;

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
        Gateway = new GatewayTraffic(_gateway.Server.CreateHandler());

        await using var context = CreateContext();
        context.Merchants.Add(new Merchant(MerchantId, "Acme", feeBps: 400));
        await context.SaveChangesAsync(CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.StopAsync(CancellationToken.None);
            _worker.Dispose();
        }

        await _gateway.DisposeAsync();
    }

    protected PaymentsDbContext CreateContext() => PostgresFixture.CreateContext(ConnectionString);

    protected HttpClient CreateGatewayClient() => _gateway.CreateClient();

    /// <summary>Builds the worker with its real services. Only the network path to the gateway is replaced.</summary>
    protected IHost BuildWorker()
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
        builder.Services.AddWorker(builder.Configuration);
        builder.Services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => Gateway));

        return _worker = builder.Build();
    }

    protected async Task<IHost> StartWorkerAsync()
    {
        var worker = BuildWorker();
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

        var response = await base.SendAsync(request, cancellationToken);
        return OnResponse is null ? response : await OnResponse(response);
    }

    public static Task<HttpResponseMessage> ServerError(HttpResponseMessage _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
}
