using Microsoft.EntityFrameworkCore;
using Npgsql;
using PaymentsLedger.Infrastructure.Persistence;
using Testcontainers.PostgreSql;

namespace PaymentsLedger.IntegrationTests;

/// <summary>Starts one PostgreSQL server and gives each test its own migrated database.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string TemplateDatabase = "migrated_template";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        await using var context = CreateContext(ConnectionStringFor(TemplateDatabase));
        await context.Database.MigrateAsync();
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"test_{Guid.NewGuid():N}";

        await using var connection = new NpgsqlConnection(ConnectionStringFor("postgres"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"CREATE DATABASE {name} TEMPLATE {TemplateDatabase}", connection);
        await command.ExecuteNonQueryAsync();

        return ConnectionStringFor(name);
    }

    public static PaymentsDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql(connectionString);
        PaymentsDbContext.ConfigureModel(options);
        return new PaymentsDbContext(options.Options);
    }

    // Pooling keeps connections open, and PostgreSQL cannot copy a template that is in use.
    private string ConnectionStringFor(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            Pooling = false
        }.ConnectionString;
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
