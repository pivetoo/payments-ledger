using System.Net;

namespace PaymentsLedger.IntegrationTests;

public class HealthTests
{
    private const string UnreachablePostgres = "Host=127.0.0.1;Port=1;Username=test;Password=test";
    private const string UnreachableRabbitMq = "amqp://test:test@127.0.0.1:1";

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task Reports_liveness_and_readiness_separately_when_dependencies_are_down(
        string path, HttpStatusCode expected)
    {
        await using var factory = new ApiFactory(UnreachablePostgres, UnreachableRabbitMq);
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(null, UnreachableRabbitMq, "ConnectionStrings:Postgres")]
    [InlineData(UnreachablePostgres, null, "ConnectionStrings:RabbitMq")]
    public async Task Startup_fails_when_a_connection_string_is_missing(
        string? postgres, string? rabbitMq, string setting)
    {
        await using var factory = new ApiFactory(postgres, rabbitMq);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(setting, exception.ToString());
    }
}
