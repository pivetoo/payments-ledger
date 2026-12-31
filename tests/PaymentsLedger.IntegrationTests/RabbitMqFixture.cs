using Testcontainers.RabbitMq;

namespace PaymentsLedger.IntegrationTests;

/// <summary>Starts one RabbitMQ server and gives each test its own virtual host.</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const string User = "test";

    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-alpine")
        .WithUsername(User).WithPassword(User).Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public async Task<string> CreateVirtualHostAsync()
    {
        var name = Guid.NewGuid().ToString("N");
        await RunAsync("add_vhost", name);
        await RunAsync("set_permissions", "-p", name, User, ".*", ".*", ".*");

        return $"amqp://{User}:{User}@{_container.Hostname}:{_container.GetMappedPublicPort(5672)}/{name}";
    }

    /// <summary>Stops the broker but not the container, so its port stays the same.</summary>
    public Task StopBrokerAsync() => RunAsync("stop_app");

    public Task StartBrokerAsync() => RunAsync("start_app");

    private async Task RunAsync(params string[] arguments)
    {
        var result = await _container.ExecAsync(["rabbitmqctl", .. arguments]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"rabbitmqctl {arguments[0]} failed: {result.Stderr}");
        }
    }
}

/// <summary>Has its own servers, so it runs in parallel with the tests that only need PostgreSQL.</summary>
[CollectionDefinition(Name)]
public sealed class WorkerCollection : ICollectionFixture<PostgresFixture>, ICollectionFixture<RabbitMqFixture>
{
    public const string Name = "worker";
}
