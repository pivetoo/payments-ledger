using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class GatewayWebhookTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    private const string Route = "/v1/gateway-webhooks/fake";

    [Fact]
    public async Task An_approval_succeeds_the_payment_and_repeating_it_has_no_effect()
    {
        var id = await CreatePaymentAsync();

        Assert.Equal(HttpStatusCode.NoContent, await NotifyAsync(Approved(id)));
        Assert.Equal(HttpStatusCode.NoContent, await NotifyAsync(Approved(id)));

        await AssertPaymentAsync(id, PaymentStatus.Succeeded, journals: 1, events: ["payment.succeeded"]);
    }

    [Fact]
    public async Task The_same_notification_received_many_times_at_once_has_one_effect()
    {
        var id = await CreatePaymentAsync();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => NotifyAsync(Approved(id))));

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NoContent, status));
        await AssertPaymentAsync(id, PaymentStatus.Succeeded, journals: 1, events: ["payment.succeeded"]);
    }

    [Fact]
    public async Task A_decline_fails_the_payment()
    {
        var id = await CreatePaymentAsync();

        Assert.Equal(HttpStatusCode.NoContent, await NotifyAsync(Declined(id)));

        await AssertPaymentAsync(id, PaymentStatus.Failed, journals: 0, events: ["payment.failed"]);
    }

    [Fact]
    public async Task A_conflicting_result_changes_nothing()
    {
        var succeeded = await CreatePaymentAsync();
        await NotifyAsync(Approved(succeeded));
        await NotifyAsync(Declined(succeeded));
        await NotifyAsync(Approved(succeeded, "ch_other"));

        await AssertPaymentAsync(succeeded, PaymentStatus.Succeeded, journals: 1, events: ["payment.succeeded"]);
        await using var context = CreateContext();
        var payment = await context.Payments.SingleAsync(CancellationToken);
        Assert.Equal("ch_1", payment.GatewayReference);
        Assert.Null(payment.FailureCode);
    }

    [Fact]
    public async Task An_approval_after_a_decline_changes_nothing()
    {
        var failed = await CreatePaymentAsync();
        await NotifyAsync(Declined(failed));
        await NotifyAsync(Approved(failed));

        await AssertPaymentAsync(failed, PaymentStatus.Failed, journals: 0, events: ["payment.failed"]);
    }

    [Fact]
    public async Task Refund_results_are_applied_once_and_conflicts_change_nothing()
    {
        var paymentId = await CreatePaymentAsync();
        await NotifyAsync(Approved(paymentId));
        Guid succeeded, failed;
        await using (var context = CreateContext())
        {
            var payment = await context.Payments.SingleAsync(CancellationToken);
            var refunds = new[] { 3_000, 2_000 }
                .Select(amount => Refund.Create(payment, amount, DateTimeOffset.UtcNow)).ToArray();
            context.Refunds.AddRange(refunds);
            Array.ForEach(refunds, refund => refund.StartProcessing(DateTimeOffset.UtcNow.AddMinutes(1)));
            await context.SaveChangesAsync(CancellationToken);
            (succeeded, failed) = (refunds[0].Id, refunds[1].Id);
        }

        foreach (var body in new[]
        {
            Approved(succeeded, "re_1"), Approved(succeeded, "re_1"), Declined(succeeded),
            Declined(failed), Declined(failed), Approved(failed, "re_2")
        })
        {
            Assert.Equal(HttpStatusCode.NoContent, await NotifyAsync(body));
        }

        await using var result = CreateContext();
        Assert.Equal(PaymentStatus.Succeeded, (await result.Refunds.SingleAsync(row => row.Id == succeeded, CancellationToken)).Status);
        Assert.Equal(PaymentStatus.Failed, (await result.Refunds.SingleAsync(row => row.Id == failed, CancellationToken)).Status);
        var refunded = await result.Payments.SingleAsync(CancellationToken);
        Assert.Equal((3_000, 0), (refunded.RefundedAmount, refunded.RefundReservedAmount));
        Assert.Equal(2, await result.LedgerJournals.CountAsync(CancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=1,v1=")]
    [InlineData("t=99999999999999999999,v1=00")]
    [InlineData("t=-9223372036854775808,v1=00")]
    public async Task Rejects_a_missing_or_malformed_signature(string? signature)
    {
        var id = await CreatePaymentAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Approved(id), signature));

        await AssertPaymentAsync(id, PaymentStatus.Processing, journals: 0, events: []);
    }

    [Fact]
    public async Task Rejects_a_signature_that_does_not_match()
    {
        var id = await CreatePaymentAsync();
        var body = Approved(id);
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(body, Sign(body, now, "other-secret")));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(body, Sign(Declined(id), now)));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(body, Sign(body, now.AddMinutes(-6))));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(body, Sign(body, now.AddMinutes(6))));
        var moved = Sign(body, now.AddMinutes(-6)).Split(',')[1];
        Assert.Equal(
            HttpStatusCode.Unauthorized, await SendAsync(body, $"t={now.ToUnixTimeSeconds()},{moved}"));

        await AssertPaymentAsync(id, PaymentStatus.Processing, journals: 0, events: []);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"reference":"01a2c9f0-7efc-7030-a985-f0c8270865e9","status":"other"}""")]
    public async Task Rejects_a_signed_body_that_cannot_be_read(string body) =>
        Assert.Equal(HttpStatusCode.BadRequest, await NotifyAsync(body));

    [Fact]
    public async Task Rejects_unknown_payments_and_providers()
    {
        var id = await CreatePaymentAsync();

        Assert.Equal(HttpStatusCode.NotFound, await NotifyAsync(Approved(Guid.NewGuid())));
        Assert.Equal(HttpStatusCode.NotFound, await NotifyAsync(Approved(id), "/v1/gateway-webhooks/other"));
    }

    [Fact]
    public async Task Rejects_results_for_operations_of_another_provider()
    {
        var paymentId = await CreatePaymentAsync();
        await NotifyAsync(Approved(paymentId));
        await using var context = CreateContext();
        var refund = Refund.Create(await context.Payments.SingleAsync(CancellationToken), 1_000, DateTimeOffset.UtcNow);
        refund.StartProcessing(DateTimeOffset.UtcNow.AddMinutes(1));
        context.Refunds.Add(refund);
        await context.SaveChangesAsync(CancellationToken);
        await context.Database.ExecuteSqlAsync($"UPDATE payments SET provider = 'other'", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, await NotifyAsync(Approved(paymentId)));
        Assert.Equal(HttpStatusCode.NotFound, await NotifyAsync(Approved(refund.Id, "re_1")));
    }

    [Fact]
    public async Task A_payment_that_was_never_submitted_is_not_changed()
    {
        var id = await CreatePaymentAsync(submitted: false);

        Assert.Equal(HttpStatusCode.Conflict, await NotifyAsync(Approved(id)));

        await AssertPaymentAsync(id, PaymentStatus.Pending, journals: 0, events: []);
    }

    [Fact]
    public async Task Rejects_a_large_body()
    {
        // The in-memory test server does not apply request size limits.
        await using var factory = CreateFactory();
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        var body = Approved(Guid.NewGuid()) + new string(' ', 20 * 1024);
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Gateway-Signature", Sign(body, DateTimeOffset.UtcNow));

        using var response = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task The_api_does_not_start_without_the_secret()
    {
        await using var factory = CreateFactory(("Gateway:WebhookSecret", ""));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Gateway:WebhookSecret", exception.ToString());
    }

    private static string Approved(Guid id, string gatewayReference = "ch_1") =>
        $$"""{"id":"{{gatewayReference}}","reference":"{{id}}","status":"approved"}""";

    private static string Declined(Guid id) =>
        $$"""{"id":"ch_1","reference":"{{id}}","status":"declined","failure_code":"card_declined"}""";

    private static string Sign(string body, DateTimeOffset at, string secret = ApiFactory.GatewayWebhookSecret)
    {
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        return $"t={timestamp},v1={Convert.ToHexStringLower(hash)}";
    }

    private Task<HttpStatusCode> NotifyAsync(string body, string route = Route) =>
        SendAsync(body, Sign(body, DateTimeOffset.UtcNow), route);

    private async Task<HttpStatusCode> SendAsync(string body, string? signature, string route = Route)
    {
        using var client = CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (signature is not null)
        {
            request.Headers.TryAddWithoutValidation("Gateway-Signature", signature);
        }

        using var response = await client.SendAsync(request, CancellationToken);
        return response.StatusCode;
    }

    private async Task<Guid> CreatePaymentAsync(bool submitted = true)
    {
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Name == "Acme", CancellationToken);
        var payment = Payment.Create(
            merchant, 10_000, Currency.BRL, "order-1", "tok_success", "fake", DateTimeOffset.UtcNow);
        if (submitted)
        {
            payment.StartProcessing(DateTimeOffset.UtcNow.AddMinutes(1));
        }

        context.Payments.Add(payment);
        await context.SaveChangesAsync(CancellationToken);
        return payment.Id;
    }

    private async Task AssertPaymentAsync(Guid id, PaymentStatus status, int journals, string[] events)
    {
        await using var context = CreateContext();
        Assert.Equal(status, (await context.Payments.SingleAsync(row => row.Id == id, CancellationToken)).Status);
        Assert.Equal(journals, await context.LedgerJournals.CountAsync(CancellationToken));
        Assert.Equal(events, await context.OutboxMessages.Select(row => row.Type).ToArrayAsync(CancellationToken));
    }
}
