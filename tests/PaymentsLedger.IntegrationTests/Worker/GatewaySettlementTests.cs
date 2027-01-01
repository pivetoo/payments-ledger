using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PaymentsLedger.Api.Auth;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Worker;

/// <summary>Imports the files that the fake gateway produces.</summary>
public sealed class GatewaySettlementTests(PostgresFixture postgres, RabbitMqFixture rabbitMq)
    : WorkerTestBase(postgres, rabbitMq)
{
    private static readonly Dictionary<string, string> Settings = new()
    {
        ["Seed:Admins:0:Name"] = "Finance",
        ["Seed:Admins:0:ClientId"] = "finance",
        ["Seed:Admins:0:ClientSecret"] = "test-secret",
        ["Settlements:ExpectedWithin"] = "00:00:00"
    };

    [Fact]
    public async Task A_file_without_discrepancies_settles_everything()
    {
        var paymentId = await CreateOperationsAsync();
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri, Settings);
        using var admin = await CreateAdminAsync(api);

        var report = await ImportAsync(admin, await GetSettlementFileAsync());

        AssertSummary(report, matched: 4);
        await using var context = CreateContext();
        var balances = new LedgerBalances(context);
        Assert.Equal(0, await balances.GetAsync(
            AccountKey.Platform(AccountCode.GatewayReceivable, Currency.BRL), CancellationToken));
        // Three charges of 10,000 with a fee of 250, less a refund of 3,000.
        Assert.Equal(26_250, await balances.GetAsync(
            AccountKey.Platform(AccountCode.Cash, Currency.BRL), CancellationToken));
        Assert.NotEqual(Guid.Empty, paymentId);
    }

    [Fact]
    public async Task Planted_discrepancies_appear_in_the_report()
    {
        await CreateOperationsAsync();
        await using var api = new ApiFactory(ConnectionString, RabbitMqUri, Settings);
        using var admin = await CreateAdminAsync(api);

        var report = await ImportAsync(admin, await GetSettlementFileAsync("?discrepancies=true"));

        AssertSummary(
            report, matched: 2, amountMismatch: 1, missingInLedger: 1, alreadySettled: 1, missingInSettlement: 1);
    }

    [Fact]
    public async Task A_file_can_be_limited_to_one_day()
    {
        await CreateOperationsAsync();

        var twoDaysAgo = await GetSettlementFileAsync($"?date={DateTime.UtcNow.AddDays(-2):yyyy-MM-dd}");
        var today = await GetSettlementFileAsync($"?date={DateTime.UtcNow:yyyy-MM-dd}");

        Assert.Single(twoDaysAgo.Trim().Split('\n'));
        Assert.Equal(5, today.Trim().Split('\n').Length);
    }

    /// <summary>Three charges, a declined one and a refund.</summary>
    private async Task<Guid> CreateOperationsAsync()
    {
        var first = await CreateSucceededPaymentAsync();
        await CreateSucceededPaymentAsync();
        await CreateSucceededPaymentAsync();
        var worker = BuildWorker();
        var (declined, declinedMessage) = await CreatePaymentAsync("tok_declined");
        await ProcessAsync(worker, declinedMessage, declined);
        var (refundId, refundMessage) = await CreateRefundAsync(first, 3_000);
        await ProcessRefundAsync(worker, refundMessage, refundId);
        return first;
    }

    private static async Task<HttpClient> CreateAdminAsync(ApiFactory api)
    {
        await api.Services.SeedClientsAsync();
        var client = api.CreateClient();
        using var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "finance",
                ["client_secret"] = "test-secret",
                ["scope"] = "ledger:admin"
            }), CancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", json.GetProperty("access_token").GetString());
        return client;
    }

    private static async Task<JsonElement> ImportAsync(HttpClient admin, string file)
    {
        using var response = await admin.PostAsync(
            "/v1/settlements?provider=fake", new StringContent(file, Encoding.UTF8, "text/csv"), CancellationToken);
        response.EnsureSuccessStatusCode();
        return await admin.GetFromJsonAsync<JsonElement>(response.Headers.Location, CancellationToken);
    }

    private static void AssertSummary(
        JsonElement report, int matched, int amountMismatch = 0, int missingInLedger = 0, int alreadySettled = 0,
        int missingInSettlement = 0)
    {
        var summary = report.GetProperty("summary");
        Assert.Equal(
            (matched, amountMismatch, missingInLedger, alreadySettled, missingInSettlement),
            (Get("matched"), Get("amount_mismatch"), Get("missing_in_ledger"), Get("already_settled"),
                Get("missing_in_settlement")));

        int Get(string name) => summary.GetProperty(name).GetInt32();
    }
}
