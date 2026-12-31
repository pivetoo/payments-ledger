using System.Net;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace PaymentsLedger.IntegrationTests;

[Trait("Requires", "Docker")]
public sealed class ReadinessTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-alpine").Build();

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await _rabbitMq.DisposeAsync();
    }

    [Fact]
    public async Task Ready_returns_200_when_dependencies_are_up()
    {
        await using var factory = new ApiFactory(_postgres.GetConnectionString(), _rabbitMq.GetConnectionString());
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_returns_200_without_rabbitmq_because_events_wait_in_the_outbox()
    {
        await using var factory = new ApiFactory(_postgres.GetConnectionString(), "amqp://test:test@127.0.0.1:1");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Degraded", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
