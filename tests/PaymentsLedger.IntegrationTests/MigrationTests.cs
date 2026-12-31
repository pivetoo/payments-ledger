using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace PaymentsLedger.IntegrationTests;

[Collection(PostgresCollection.Name)]
[Trait("Requires", "Docker")]
public sealed class MigrationTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Payments_created_before_the_outbox_existed_receive_their_event()
    {
        await using var context = PostgresFixture.CreateContext(await postgres.CreateDatabaseAsync());
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("AddPayments", CancellationToken);
        var paymentId = Guid.CreateVersion7();
        await context.Database.ExecuteSqlAsync(
            $"""
            WITH merchant AS (
                INSERT INTO merchants (id, name, fee_bps) VALUES (gen_random_uuid(), 'Acme', 400) RETURNING id)
            INSERT INTO payments
                (id, merchant_id, amount, fee_amount, currency, reference, payment_token, status,
                 refunded_amount, created_at)
            SELECT {paymentId}, id, 10000, 400, 'BRL', 'order-1', 'tok_success', 'pending', 0, now() FROM merchant
            """, CancellationToken);

        await migrator.MigrateAsync(cancellationToken: CancellationToken);

        var message = await context.OutboxMessages.SingleAsync(CancellationToken);
        Assert.Equal("payment.created", message.Type);
        Assert.Equal($$"""{"payment_id":"{{paymentId}}"}""", message.Payload);
        Assert.Null(message.PublishedAt);
    }
}
