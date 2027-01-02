using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Api;

/// <summary>The fee of Acme is 4% and the fee of Globex is 2.5%.</summary>
public sealed class LedgerQueryTests(PostgresFixture postgres) : LedgerApiTestBase(postgres)
{
    [Fact]
    public async Task A_merchant_sees_its_balance_in_each_currency()
    {
        await AddPaymentAsync(10_000);
        var (paymentId, _) = await AddPaymentAsync(5_000);
        await AddRefundAsync(paymentId, 1_000);
        await AddPaymentAsync(700, currency: Currency.USD);
        await AddPaymentAsync(9_999, succeed: false);
        await AddPaymentAsync(20_000, merchantName: "Globex");
        using var acme = await CreateClientAsync();
        using var globex = await CreateClientAsync("globex");

        Assert.Equal(["BRL 13400", "USD 672"], await GetBalancesAsync(acme));
        Assert.Equal(["BRL 19500"], await GetBalancesAsync(globex));
    }

    [Fact]
    public async Task A_balance_is_negative_when_refunds_exceed_what_the_merchant_received()
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        await AddRefundAsync(paymentId, 10_000);
        using var client = await CreateClientAsync();

        // The platform fee is not returned.
        Assert.Equal(["BRL -400"], await GetBalancesAsync(client));
    }

    [Fact]
    public async Task A_merchant_without_movements_has_no_balances()
    {
        using var client = await CreateClientAsync();

        Assert.Empty(await GetBalancesAsync(client));
    }

    [Fact]
    public async Task An_admin_sees_the_debits_and_credits_of_every_journal()
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        await AddRefundAsync(paymentId, 3_000);
        using var admin = await CreateAdminAsync();

        var page = await GetJournalsAsync(admin);

        var (refund, payment) = (page.GetProperty("data")[0], page.GetProperty("data")[1]);
        Assert.Equal(2, page.GetProperty("data").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
        Assert.Equal("payment_succeeded", payment.GetProperty("event_type").GetString());
        Assert.Equal(paymentId, payment.GetProperty("source_id").GetGuid());
        Assert.Equal(paymentId, payment.GetProperty("payment_id").GetGuid());
        Assert.InRange(
            payment.GetProperty("occurred_at").GetDateTimeOffset(),
            DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow);
        Assert.Equal(
            ["debit gateway_receivable 10000 BRL", "credit merchant_payable 9600 BRL", "credit platform_fee_revenue 400 BRL"],
            DescribeEntries(payment));
        Assert.Equal("refund_succeeded", refund.GetProperty("event_type").GetString());
        Assert.NotEqual(paymentId, refund.GetProperty("source_id").GetGuid());
        Assert.Equal(paymentId, refund.GetProperty("payment_id").GetGuid());
        Assert.Equal(
            ["debit merchant_payable 3000 BRL", "credit gateway_receivable 3000 BRL"], DescribeEntries(refund));
        var entries = refund.GetProperty("entries");
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Name == "Acme", CancellationToken);
        Assert.Equal(merchant.Id, entries[0].GetProperty("merchant_id").GetGuid());
        Assert.Equal(JsonValueKind.Null, entries[1].GetProperty("merchant_id").ValueKind);
    }

    [Fact]
    public async Task Journals_can_be_filtered_by_payment_including_its_refunds_and_settlements()
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        var (otherId, _) = await AddPaymentAsync(10_000);
        await AddRefundAsync(paymentId, 1_000);
        await AddRefundAsync(paymentId, 2_000);
        await AddRefundAsync(otherId, 3_000);
        await using (var context = CreateContext())
        {
            await new LedgerWriter(context).AddAsync(
                [LedgerJournals.PaymentSettled(paymentId, 10_000, 250, Currency.BRL, DateTimeOffset.UtcNow)],
                CancellationToken);
            await context.SaveChangesAsync(CancellationToken);
        }

        using var admin = await CreateAdminAsync();

        var journals = (await GetJournalsAsync(admin, $"?payment_id={paymentId}")).GetProperty("data");
        var unknown = await GetJournalsAsync(admin, $"?payment_id={Guid.NewGuid()}");

        Assert.Equal(
            ["payment_settled", "refund_succeeded", "refund_succeeded", "payment_succeeded"],
            journals.EnumerateArray().Select(row => row.GetProperty("event_type").GetString()!));
        Assert.All(journals.EnumerateArray(), row => Assert.Equal(paymentId, row.GetProperty("payment_id").GetGuid()));
        Assert.Empty(unknown.GetProperty("data").EnumerateArray());
    }

    [Theory]
    [InlineData(false, 3, new[] { 2, 2, 2 })]
    [InlineData(true, 3, new[] { 2, 2 })]
    [InlineData(true, 4, new[] { 2, 2, 1 })]
    public async Task Pages_contain_every_journal_once_and_newest_first(bool filtered, int refunds, int[] sizes)
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        var (otherId, _) = await AddPaymentAsync(10_000);
        await AddRefundAsync(otherId, 100);
        for (var i = 0; i < refunds; i++)
        {
            await AddRefundAsync(paymentId, 100);
        }

        using var admin = await CreateAdminAsync();
        var filter = filtered ? $"&payment_id={paymentId}" : "";
        var expected = (await GetJournalsAsync(admin)).GetProperty("data").EnumerateArray()
            .Where(row => !filtered || row.GetProperty("payment_id").GetGuid() == paymentId)
            .Select(row => row.GetProperty("id").GetGuid()).ToArray();
        var pages = new List<Guid[]>();

        for (var cursor = ""; ;)
        {
            var page = await GetJournalsAsync(admin, $"?limit=2{filter}{cursor}");
            pages.Add(Ids(page));
            if (page.GetProperty("next_cursor").ValueKind == JsonValueKind.Null)
            {
                break;
            }

            cursor = $"&cursor={page.GetProperty("next_cursor").GetGuid()}";
        }

        Assert.Equal(sizes, pages.Select(page => page.Length));
        Assert.Equal(expected, pages.SelectMany(page => page));
    }

    [Fact]
    public async Task A_page_has_20_journals_by_default()
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        for (var i = 0; i < 20; i++)
        {
            await AddRefundAsync(paymentId, 1);
        }

        using var admin = await CreateAdminAsync();

        var page = await GetJournalsAsync(admin);

        Assert.Equal(20, Ids(page).Length);
        Assert.Equal(Ids(page)[^1], page.GetProperty("next_cursor").GetGuid());
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?payment_id=abc")]
    [InlineData("?cursor=abc")]
    public async Task Rejects_invalid_parameters(string query)
    {
        using var admin = await CreateAdminAsync();

        using var response = await admin.GetAsync($"/v1/ledger/journals{query}", CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Balances_are_for_merchants_and_journals_are_for_admins()
    {
        using var anonymous = CreateAnonymousClient();
        using var merchant = await CreateClientAsync();
        using var writer = await CreateClientAsync(scope: "payments:write");
        using var admin = await CreateAdminAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(anonymous, "/v1/balances"));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(anonymous, "/v1/ledger/journals"));
        Assert.Equal(HttpStatusCode.Forbidden, await GetStatusAsync(writer, "/v1/balances"));
        Assert.Equal(HttpStatusCode.Forbidden, await GetStatusAsync(admin, "/v1/balances"));
        Assert.Equal(HttpStatusCode.Forbidden, await GetStatusAsync(merchant, "/v1/ledger/journals"));
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, CancellationToken);
        return response.StatusCode;
    }

    private static async Task<string[]> GetBalancesAsync(HttpClient client)
    {
        var json = await client.GetFromJsonAsync<JsonElement>("/v1/balances", CancellationToken);
        return [.. json.GetProperty("data").EnumerateArray()
            .Select(row => $"{row.GetProperty("currency")} {row.GetProperty("amount")}")];
    }

    private static Task<JsonElement> GetJournalsAsync(HttpClient client, string query = "") =>
        client.GetFromJsonAsync<JsonElement>($"/v1/ledger/journals{query}", CancellationToken);

    private static Guid[] Ids(JsonElement page) =>
        [.. page.GetProperty("data").EnumerateArray().Select(row => row.GetProperty("id").GetGuid())];

    private static IEnumerable<string> DescribeEntries(JsonElement journal) =>
        journal.GetProperty("entries").EnumerateArray().Select(entry => string.Join(
            ' ', entry.GetProperty("direction"), entry.GetProperty("account"), entry.GetProperty("amount"),
            entry.GetProperty("currency")));
}
