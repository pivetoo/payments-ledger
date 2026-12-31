using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class RefundsTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    [Fact]
    public async Task Creates_a_partial_refund_and_reserves_its_amount()
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        using var response = await PostRefundAsync(client, paymentId, "key", new { amount = 3_000 });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await ReadJsonAsync(response);
        var refundId = body.GetProperty("id").GetGuid();
        Assert.Equal($"/v1/refunds/{refundId}", response.Headers.Location?.ToString());
        Assert.Equal(paymentId, body.GetProperty("payment_id").GetGuid());
        Assert.Equal("pending", body.GetProperty("status").GetString());
        Assert.Equal(3_000, body.GetProperty("amount").GetInt64());
        Assert.Equal("BRL", body.GetProperty("currency").GetString());
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 3_000);

        await using var context = CreateContext();
        var message = await context.OutboxMessages.SingleAsync(CancellationToken);
        Assert.Equal("refund.created", message.Type);
        Assert.Equal($$"""{"payment_id":"{{paymentId}}","refund_id":"{{refundId}}"}""", message.Payload);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    public async Task Without_an_amount_everything_that_remains_is_refunded(string body)
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();
        (await PostRefundAsync(client, paymentId, "first", new { amount = 3_000 })).EnsureSuccessStatusCode();
        using var content = new StringContent(body);
        content.Headers.ContentType = body.Length == 0 ? null : new MediaTypeHeaderValue("application/json");

        using var response = await PostRefundAsync(client, paymentId, "second", content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(7_000, (await ReadJsonAsync(response)).GetProperty("amount").GetInt64());
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 10_000);

        using var nothingLeft = await PostRefundAsync(client, paymentId, "third", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nothingLeft.StatusCode);
    }

    [Fact]
    public async Task Ten_concurrent_refunds_never_exceed_the_amount_paid()
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(
            i => PostRefundAsync(client, paymentId, $"key-{i}", new { amount = 3_000 })));

        Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.Accepted));
        Assert.Equal(7, responses.Count(response => response.StatusCode == HttpStatusCode.UnprocessableEntity));
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 9_000);
        await using var context = CreateContext();
        Assert.Equal(3, await context.Refunds.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Ten_concurrent_requests_with_one_key_create_one_refund()
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(
            _ => PostRefundAsync(client, paymentId, "same-key", new { amount = 1_000 })));

        Assert.All(responses, response =>
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict }));
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 1_000);
    }

    [Fact]
    public async Task One_key_belongs_to_one_payment_and_amount()
    {
        var first = await CreatePaymentAsync();
        var second = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        using var original = await PostRefundAsync(client, first, "key", new { amount = 1_000 });
        using var repeated = await PostRefundAsync(client, first, "key", new { amount = 1_000 });
        using var otherAmount = await PostRefundAsync(client, first, "key", new { amount = 2_000 });
        using var otherPayment = await PostRefundAsync(client, second, "key", new { amount = 1_000 });

        Assert.Equal(
            await original.Content.ReadAsStringAsync(CancellationToken),
            await repeated.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, otherAmount.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, otherPayment.StatusCode);
        await AssertAmountsAsync(first, refunded: 0, reserved: 1_000);
        await AssertAmountsAsync(second, refunded: 0, reserved: 0);
    }

    [Fact]
    public async Task A_rejected_refund_can_be_corrected_with_the_same_key()
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        using var rejected = await PostRefundAsync(client, paymentId, "key", new { amount = 10_001 });
        using var corrected = await PostRefundAsync(client, paymentId, "key", new { amount = 10_000 });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, corrected.StatusCode);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Processing)]
    [InlineData(PaymentStatus.Failed)]
    public async Task Only_succeeded_payments_can_be_refunded(PaymentStatus status)
    {
        var paymentId = await CreatePaymentAsync(status);
        using var client = await CreateClientAsync();

        using var response = await PostRefundAsync(client, paymentId, "key", new { amount = 1 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 0);
    }

    [Theory]
    [InlineData("""{"amount": 0}""")]
    [InlineData("""{"amount": -1}""")]
    [InlineData("""{"amount": 10.5}""")]
    [InlineData("""{"amount": "100"}""")]
    [InlineData("""{"amount": 100000000000}""")]
    [InlineData("""{"amonut": 100}""")]
    [InlineData("[]")]
    public async Task Rejects_invalid_bodies(string json)
    {
        var paymentId = await CreatePaymentAsync();
        using var client = await CreateClientAsync();

        using var response = await PostRefundAsync(
            client, paymentId, "key", new StringContent(json, new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 0);
    }

    [Fact]
    public async Task The_idempotency_key_is_required()
    {
        using var client = await CreateClientAsync();

        using var response = await PostRefundAsync(client, await CreatePaymentAsync(), null, new { amount = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Merchants_cannot_refund_or_see_each_other()
    {
        var paymentId = await CreatePaymentAsync();
        using var acme = await CreateClientAsync();
        using var globex = await CreateClientAsync("globex");
        using var created = await PostRefundAsync(acme, paymentId, "key", new { amount = 1_000 });
        var location = created.Headers.Location;

        using var foreignRefund = await PostRefundAsync(globex, paymentId, "key", new { amount = 1_000 });
        using var foreignRead = await globex.GetAsync(location, CancellationToken);
        using var ownRead = await acme.GetAsync(location, CancellationToken);
        using var unknown = await acme.GetAsync($"/v1/refunds/{Guid.NewGuid()}", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, foreignRefund.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ownRead.StatusCode);
        Assert.Equal(1_000, (await ReadJsonAsync(ownRead)).GetProperty("amount").GetInt64());
        await AssertAmountsAsync(paymentId, refunded: 0, reserved: 1_000);
    }

    [Fact]
    public async Task Scopes_are_required()
    {
        var paymentId = await CreatePaymentAsync();
        using var reader = await CreateClientAsync(scope: "payments:read");
        using var writer = await CreateClientAsync(scope: "payments:write");
        using var anonymous = CreateAnonymousClient();

        using var write = await PostRefundAsync(reader, paymentId, "key", new { amount = 1 });
        using var read = await writer.GetAsync($"/v1/refunds/{Guid.NewGuid()}", CancellationToken);
        using var noToken = await PostRefundAsync(anonymous, paymentId, "key", new { amount = 1 });

        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
    }

    [Theory]
    [InlineData(10_001, 0)]
    [InlineData(0, 10_001)]
    [InlineData(5_001, 5_000)]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    public async Task The_database_rejects_refunds_above_the_amount_paid(long refunded, long reserved)
    {
        await CreatePaymentAsync();
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => context.Database.ExecuteSqlAsync(
                $"UPDATE payments SET refunded_amount = {refunded}, refund_reserved_amount = {reserved}",
                CancellationToken));

        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    private static Task<HttpResponseMessage> PostRefundAsync(
        HttpClient client, Guid paymentId, string? key, object body) =>
        PostRefundAsync(client, paymentId, key, JsonContent.Create(body));

    private static Task<HttpResponseMessage> PostRefundAsync(
        HttpClient client, Guid paymentId, string? key, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/payments/{paymentId}/refunds")
        {
            Content = content
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return client.SendAsync(request, CancellationToken);
    }

    private async Task<Guid> CreatePaymentAsync(PaymentStatus status = PaymentStatus.Succeeded)
    {
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Name == "Acme", CancellationToken);
        var now = DateTimeOffset.UtcNow;
        var payment = Payment.Create(merchant, 10_000, Currency.BRL, "order-1", "tok_success", "fake", now);
        if (status != PaymentStatus.Pending)
        {
            payment.StartProcessing(now.AddMinutes(1));
        }

        if (status == PaymentStatus.Succeeded)
        {
            payment.Succeed($"ch_{payment.Id}");
        }

        if (status == PaymentStatus.Failed)
        {
            payment.Fail(null, "card_declined");
        }

        context.Payments.Add(payment);
        await context.SaveChangesAsync(CancellationToken);
        return payment.Id;
    }

    private async Task AssertAmountsAsync(Guid paymentId, long refunded, long reserved)
    {
        await using var context = CreateContext();
        var payment = await context.Payments.SingleAsync(row => row.Id == paymentId, CancellationToken);
        Assert.Equal(refunded, payment.RefundedAmount);
        Assert.Equal(reserved, payment.RefundReservedAmount);
    }
}
