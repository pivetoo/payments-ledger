using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;
using PaymentsLedger.Infrastructure.Telemetry;

namespace PaymentsLedger.IntegrationTests.Api;

/// <summary>Creates payments and refunds together with their journals, as the worker does.</summary>
public abstract class LedgerApiTestBase(PostgresFixture postgres) : ApiTestBase(postgres)
{
    private static readonly PaymentMetrics Metrics = new(new ServiceCollection().AddMetrics()
        .BuildServiceProvider().GetRequiredService<IMeterFactory>());

    private int _references;

    protected Task<HttpClient> CreateAdminAsync(ApiFactory? factory = null) =>
        CreateClientAsync("finance", AdminScope, factory);

    protected async Task<(Guid Id, string GatewayReference)> AddPaymentAsync(
        long amount, bool succeed = true, DateTimeOffset? succeededAt = null, string provider = "fake",
        string merchantName = "Acme", Currency currency = Currency.BRL)
    {
        var reference = $"ch_{++_references}";
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Name == merchantName, CancellationToken);
        var payment = Payment.Create(
            merchant, amount, currency, "order-1", "tok_success", provider, DateTimeOffset.UtcNow);
        payment.StartProcessing(DateTimeOffset.UtcNow);
        context.Payments.Add(payment);
        await context.SaveChangesAsync(CancellationToken);

        if (succeed)
        {
            await SucceedAsync(payment.Id, reference, succeededAt);
        }

        return (payment.Id, reference);
    }

    protected Task SucceedAsync(Guid paymentId, string reference, DateTimeOffset? at = null) =>
        RecordAsync(paymentId, GatewayResult.Approved(reference), at);

    protected async Task RecordAsync(Guid paymentId, GatewayResult result, DateTimeOffset? at = null)
    {
        await using var context = CreateContext();
        await new PaymentResults(
                context, new LedgerWriter(context), new FixedTime(at), Metrics,
                NullLogger<PaymentResults>.Instance)
            .RecordAsync(paymentId, result, CancellationToken);
    }

    protected async Task<string> AddRefundAsync(
        Guid paymentId, long amount, GatewayResult? result = null, DateTimeOffset? succeededAt = null)
    {
        result ??= GatewayResult.Approved($"re_{++_references}");
        await using var context = CreateContext();
        var payment = await context.Payments.SingleAsync(row => row.Id == paymentId, CancellationToken);
        var refund = Refund.Create(payment, amount, DateTimeOffset.UtcNow);
        refund.StartProcessing(DateTimeOffset.UtcNow);
        context.Refunds.Add(refund);
        await context.SaveChangesAsync(CancellationToken);
        context.ChangeTracker.Clear();
        await new RefundResults(
                context, new LedgerWriter(context), new FixedTime(succeededAt), Metrics,
                NullLogger<RefundResults>.Instance)
            .RecordAsync(refund.Id, result, CancellationToken);
        return result.GatewayReference!;
    }

    private sealed class FixedTime(DateTimeOffset? now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now ?? DateTimeOffset.UtcNow;
    }
}
