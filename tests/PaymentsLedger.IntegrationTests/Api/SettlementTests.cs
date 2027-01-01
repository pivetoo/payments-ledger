using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Settlements;
using PaymentsLedger.Infrastructure.Payments;
using PaymentsLedger.Infrastructure.Persistence;

namespace PaymentsLedger.IntegrationTests.Api;

public sealed class SettlementTests(PostgresFixture postgres) : ApiTestBase(postgres)
{
    private const string Header = "gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at";

    private int _references;

    [Fact]
    public async Task A_matching_charge_is_settled_in_the_ledger()
    {
        var (_, reference) = await AddPaymentAsync(10_000);
        using var admin = await CreateAdminAsync();

        var import = await ImportAsync(admin, Charge(reference, 10_000, 250));

        AssertCounts(import, matched: 1);
        Assert.Equal(1, import.GetProperty("lines").GetInt32());
        await AssertBalancesAsync(cash: 9_750, receivable: 0, gatewayFees: 250);
        await using var context = CreateContext();
        var journal = await context.LedgerJournals.SingleAsync(
            row => row.EventType == JournalEventType.PaymentSettled, CancellationToken);
        Assert.Equal(SettledAt, journal.OccurredAt);
    }

    [Fact]
    public async Task A_matching_refund_is_settled_with_its_fee()
    {
        var (paymentId, reference) = await AddPaymentAsync(10_000);
        var refundReference = await AddRefundAsync(paymentId, 3_000);
        using var admin = await CreateAdminAsync();

        var import = await ImportAsync(admin, Charge(reference, 10_000, 250), Refund(refundReference, 3_000, 50));

        AssertCounts(import, matched: 2);
        await AssertBalancesAsync(cash: 9_750 - 3_050, receivable: 0, gatewayFees: 300);
    }

    [Fact]
    public async Task Differences_are_reported_and_change_nothing()
    {
        var (wrongAmountId, wrongAmount) = await AddPaymentAsync(10_000);
        var (_, wrongCurrency) = await AddPaymentAsync(500);
        var (_, good) = await AddPaymentAsync(700);
        using var admin = await CreateAdminAsync();

        var import = await ImportAsync(admin,
            Charge(wrongAmount, 9_999, 0),
            Charge(wrongCurrency, 500, 0, "USD"),
            Charge("ch_unknown", 100, 0),
            Refund(good, 700, 0), // A refund line cannot settle a charge.
            Charge(good, 700, 0),
            Charge(good, 700, 0));
        var report = await GetReportAsync(admin, import);

        AssertCounts(import, matched: 1, amountMismatch: 2, missingInLedger: 2, alreadySettled: 1);
        AssertCounts(report.GetProperty("summary"), matched: 1, amountMismatch: 2, missingInLedger: 2, alreadySettled: 1);
        var discrepancies = report.GetProperty("discrepancies").EnumerateArray().ToArray();
        Assert.Equal(
            ["2 amount_mismatch", "3 amount_mismatch", "4 missing_in_ledger", "5 missing_in_ledger", "7 already_settled"],
            discrepancies.Select(row => $"{row.GetProperty("line_number")} {row.GetProperty("result")}"));
        Assert.Equal(wrongAmountId, discrepancies[0].GetProperty("payment_id").GetGuid());
        Assert.Equal(9_999, discrepancies[0].GetProperty("gross_amount").GetInt64());
        Assert.Equal(10_000, discrepancies[0].GetProperty("expected_amount").GetInt64());
        Assert.Equal("BRL", discrepancies[1].GetProperty("expected_currency").GetString());
        Assert.Equal(JsonValueKind.Null, discrepancies[2].GetProperty("expected_amount").ValueKind);
        await AssertBalancesAsync(cash: 700, receivable: 10_500, gatewayFees: 0);
    }

    [Fact]
    public async Task Only_successful_operations_can_be_settled()
    {
        var (declinedId, _) = await AddPaymentAsync(10_000, succeed: false);
        await RecordAsync(declinedId, GatewayResult.Declined("ch_declined", "card_declined"));
        using var admin = await CreateAdminAsync();

        AssertCounts(await ImportAsync(admin, Charge("ch_declined", 10_000, 0)), missingInLedger: 1);
    }

    [Fact]
    public async Task Refunds_follow_the_same_rules_as_charges()
    {
        var (paymentId, _) = await AddPaymentAsync(10_000);
        var settled = await AddRefundAsync(paymentId, 1_000);
        var wrongAmount = await AddRefundAsync(paymentId, 2_000);
        await AddRefundAsync(paymentId, 3_000, GatewayResult.Declined("re_declined", "insufficient_funds"));
        using var admin = await CreateAdminAsync();
        AssertCounts(await ImportAsync(admin, Refund(settled, 1_000, 0)), matched: 1);

        var import = await ImportAsync(
            admin, Refund(settled, 1_000, 0), Refund(wrongAmount, 1_999, 0), Refund("re_declined", 3_000, 0));

        AssertCounts(import, alreadySettled: 1, amountMismatch: 1, missingInLedger: 1);
        var mismatch = (await GetReportAsync(admin, import)).GetProperty("discrepancies")[1];
        Assert.Equal(2_000, mismatch.GetProperty("expected_amount").GetInt64());
        Assert.Equal("BRL", mismatch.GetProperty("expected_currency").GetString());
        Assert.Equal(paymentId, mismatch.GetProperty("payment_id").GetGuid());
        await AssertBalancesAsync(cash: -1_000, receivable: 10_000 - 2_000, gatewayFees: 0);
    }

    [Fact]
    public async Task A_second_refund_with_the_same_reference_is_not_hidden()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-5);
        var (paymentId, charge) = await AddPaymentAsync(10_000, succeededAt: old);
        await AddRefundAsync(paymentId, 3_000, GatewayResult.Approved("re_same"), old);
        await AddRefundAsync(paymentId, 3_000, GatewayResult.Approved("re_same"), old);
        using var admin = await CreateAdminAsync();

        var import = await ImportAsync(admin, Charge(charge, 10_000, 0), Refund("re_same", 3_000, 0));

        AssertCounts(import, matched: 2);
        var missing = (await GetReportAsync(admin, import)).GetProperty("missing_in_settlement");
        Assert.Equal("re_same", Assert.Single(missing.EnumerateArray()).GetProperty("gateway_reference").GetString());
    }

    [Fact]
    public async Task Operations_of_another_provider_are_neither_settled_nor_reported()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-5);
        var (paymentId, charge) = await AddPaymentAsync(10_000, succeededAt: old, provider: "other");
        var refund = await AddRefundAsync(paymentId, 3_000, succeededAt: old);
        var (inNoFile, _) = await AddPaymentAsync(10_000, succeededAt: old, provider: "other");
        await AddRefundAsync(inNoFile, 3_000, succeededAt: old);
        using var admin = await CreateAdminAsync();

        var import = await ImportAsync(admin, Charge(charge, 10_000, 0), Refund(refund, 3_000, 0));
        var later = await ImportAsync(admin, Charge("ch_unknown", 1, 0));

        AssertCounts(import, missingInLedger: 2);
        Assert.Empty((await GetReportAsync(admin, later)).GetProperty("missing_in_settlement").EnumerateArray());
    }

    [Theory]
    [InlineData("ch_2,charge,100,0,99,BRL,2026-12-15T12:00:00Z")]
    [InlineData("not a line")]
    public async Task A_malformed_file_is_rejected_and_stores_nothing(string badLine)
    {
        var (_, reference) = await AddPaymentAsync(10_000);
        using var admin = await CreateAdminAsync();

        using var response = await PostAsync(admin, File(Charge(reference, 10_000, 250), badLine));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var errors = (await ReadJsonAsync(response)).GetProperty("errors");
        Assert.Equal("line 3", Assert.Single(errors.EnumerateObject()).Name);
        await using var context = CreateContext();
        Assert.False(await context.Settlements.AnyAsync(CancellationToken));
        Assert.False(await context.SettlementLines.AnyAsync(CancellationToken));
        await AssertBalancesAsync(cash: 0, receivable: 10_000, gatewayFees: 0);

        // The corrected file is accepted.
        AssertCounts(await ImportAsync(admin, Charge(reference, 10_000, 250)), matched: 1);
    }

    [Fact]
    public async Task The_same_file_is_imported_once_even_with_simultaneous_requests()
    {
        var (_, reference) = await AddPaymentAsync(10_000);
        using var admin = await CreateAdminAsync();
        var file = File(Charge(reference, 10_000, 250));

        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var response = await PostAsync(admin, file);
            return response.StatusCode;
        }));
        using var later = await PostAsync(admin, file);

        Assert.Single(statuses, HttpStatusCode.Created);
        Assert.Equal(9, statuses.Count(status => status == HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.Conflict, later.StatusCode);
        await using var context = CreateContext();
        Assert.Equal(
            (await context.Settlements.SingleAsync(CancellationToken)).Id,
            (await ReadJsonAsync(later)).GetProperty("settlement_id").GetGuid());
        Assert.Equal(1, await context.SettlementLines.CountAsync(CancellationToken));
        await AssertBalancesAsync(cash: 9_750, receivable: 0, gatewayFees: 250);
    }

    [Fact]
    public async Task An_import_that_waits_too_long_for_another_one_can_be_tried_again()
    {
        await using var factory = CreateFactory(("Settlements:ImportWait", "00:00:00.200"));
        using var admin = await CreateAdminAsync(factory);
        await using var context = CreateContext();
        await using var running = await context.Database.BeginTransactionAsync(CancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended('settlements', 0))", CancellationToken);

        using var busy = await PostAsync(admin, File(Charge("ch_1", 1, 0)));
        await running.RollbackAsync(CancellationToken);
        using var retry = await PostAsync(admin, File(Charge("ch_1", 1, 0)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.NotNull(busy.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task Simultaneous_files_with_the_same_line_settle_it_once()
    {
        var (_, shared) = await AddPaymentAsync(10_000);
        using var admin = await CreateAdminAsync();

        var imports = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            ImportAsync(admin, Charge(shared, 10_000, 250), Charge($"ch_unknown_{i}", 1, 0))));

        Assert.Equal(1, imports.Sum(import => import.GetProperty("matched").GetInt32()));
        Assert.Equal(9, imports.Sum(import => import.GetProperty("already_settled").GetInt32()));
        await AssertBalancesAsync(cash: 9_750, receivable: 0, gatewayFees: 250);
    }

    [Fact]
    public async Task A_success_recorded_after_the_import_is_settled_by_the_next_one()
    {
        var (paymentId, reference) = await AddPaymentAsync(10_000, succeed: false);
        using var admin = await CreateAdminAsync();
        var first = await ImportAsync(admin, Charge(reference, 10_000, 250), Charge("ch_unknown", 5, 0));
        AssertCounts(first, missingInLedger: 2);

        await SucceedAsync(paymentId, reference);
        await AssertBalancesAsync(cash: 0, receivable: 10_000, gatewayFees: 0);
        var second = await ImportAsync(admin, Charge(reference, 10_000, 250));

        // The earlier line came first, so the repeated one in the new file is the duplicate.
        Assert.Equal(1, second.GetProperty("earlier_lines_resolved").GetInt32());
        AssertCounts(second, alreadySettled: 1);
        AssertCounts((await GetReportAsync(admin, first)).GetProperty("summary"), matched: 1, missingInLedger: 1);
        await AssertBalancesAsync(cash: 9_750, receivable: 0, gatewayFees: 250);
    }

    [Fact]
    public async Task Lines_of_another_provider_are_not_evaluated()
    {
        var (_, reference) = await AddPaymentAsync(10_000, succeededAt: DateTimeOffset.UtcNow.AddDays(-5));
        await using (var context = CreateContext())
        {
            var entry = new SettlementEntry(
                2, reference, SettlementLineType.Charge, 10_000, 250, Currency.BRL, SettledAt);
            var settlement = new Settlement("other", new byte[32], [entry], DateTimeOffset.UtcNow);
            settlement.Lines.Single().SetResult(SettlementResult.MissingInLedger, null);
            context.Settlements.Add(settlement);
            await context.SaveChangesAsync(CancellationToken);
        }

        using var admin = await CreateAdminAsync();
        var import = await ImportAsync(admin, Charge("ch_unknown", 1, 0));

        Assert.Equal(0, import.GetProperty("earlier_lines_resolved").GetInt32());
        Assert.Single((await GetReportAsync(admin, import)).GetProperty("missing_in_settlement").EnumerateArray());
        await AssertBalancesAsync(cash: 0, receivable: 10_000, gatewayFees: 0);
        await using var verification = CreateContext();
        Assert.Equal(2, await verification.SettlementLines.CountAsync(
            line => line.Result == SettlementResult.MissingInLedger, CancellationToken));
    }

    [Fact]
    public async Task A_corrected_line_settles_what_an_earlier_one_could_not()
    {
        var (_, reference) = await AddPaymentAsync(10_000);
        using var admin = await CreateAdminAsync();
        AssertCounts(await ImportAsync(admin, Charge(reference, 9_000, 0)), amountMismatch: 1);

        AssertCounts(await ImportAsync(admin, Charge(reference, 10_000, 0)), matched: 1);

        await AssertBalancesAsync(cash: 10_000, receivable: 0, gatewayFees: 0);
    }

    [Fact]
    public async Task Operations_absent_from_every_file_are_reported_after_two_days()
    {
        var now = DateTimeOffset.UtcNow;
        var (oldId, oldReference) = await AddPaymentAsync(10_000, succeededAt: now.AddHours(-49));
        await AddPaymentAsync(20_000, succeededAt: now.AddHours(-47));
        var (_, wrongAmount) = await AddPaymentAsync(300, succeededAt: now.AddDays(-5));
        var oldRefund = await AddRefundAsync(oldId, 400, succeededAt: now.AddHours(-48.5));
        await AddRefundAsync(oldId, 600, succeededAt: now.AddHours(-47));
        await AddPaymentAsync(500, succeed: false);
        using var admin = await CreateAdminAsync();

        var report = await GetReportAsync(admin, await ImportAsync(
            admin,
            Charge(wrongAmount, 1, 0),
            Refund(oldReference, 10_000, 0))); // The wrong type, so the charge is still missing.

        Assert.Equal(2, report.GetProperty("summary").GetProperty("missing_in_settlement").GetInt32());
        var missing = report.GetProperty("missing_in_settlement").EnumerateArray().ToArray();
        Assert.Equal([oldReference, oldRefund], missing.Select(row => row.GetProperty("gateway_reference").GetString()!));
        Assert.Equal(["charge", "refund"], missing.Select(row => row.GetProperty("type").GetString()!));
        Assert.All(missing, row => Assert.Equal(oldId, row.GetProperty("payment_id").GetGuid()));
        Assert.Equal([10_000, 400], missing.Select(row => row.GetProperty("amount").GetInt64()));
    }

    [Fact]
    public async Task The_expected_period_can_be_changed()
    {
        await AddPaymentAsync(10_000, succeededAt: DateTimeOffset.UtcNow.AddHours(-3));
        await using var factory = CreateFactory(("Settlements:ExpectedWithin", "02:00:00"));
        using var admin = await CreateAdminAsync(factory);

        var report = await GetReportAsync(admin, await ImportAsync(admin, Charge("ch_unknown", 1, 0)));

        Assert.Single(report.GetProperty("missing_in_settlement").EnumerateArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("?provider=")]
    [InlineData("?provider=other")]
    public async Task The_provider_must_be_known(string query)
    {
        using var admin = await CreateAdminAsync();

        using var response = await PostAsync(admin, File(Charge("ch_1", 1, 0)), query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadJsonAsync(response)).GetProperty("errors").TryGetProperty("provider", out _));
    }

    [Fact]
    public async Task Only_csv_within_the_size_limit_is_accepted()
    {
        // The in-memory test server does not apply request size limits.
        await using var factory = CreateFactory();
        factory.UseKestrel(0);
        using var admin = await CreateAdminAsync(factory);

        using var json = await admin.PostAsJsonAsync("/v1/settlements?provider=fake", new { }, CancellationToken);
        using var large = await PostAsync(admin, File(new string('a', 1_100_000)));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
    }

    [Fact]
    public async Task Admin_and_merchant_access_are_separate()
    {
        using var anonymous = CreateAnonymousClient();
        using var merchant = await CreateClientAsync();
        using var admin = await CreateAdminAsync();
        var file = File(Charge("ch_1", 1, 0));
        var report = $"/v1/settlements/{Guid.NewGuid()}/reconciliation";

        using var withoutToken = await PostAsync(anonymous, file);
        using var merchantImport = await PostAsync(merchant, file);
        using var merchantReport = await merchant.GetAsync(report, CancellationToken);
        using var adminReport = await admin.GetAsync(report, CancellationToken);
        using var adminPayments = await admin.GetAsync("/v1/payments", CancellationToken);
        using var merchantToken = await RequestTokenAsync(anonymous, "acme", Secret, AdminScope);
        using var adminToken = await RequestTokenAsync(anonymous, "finance", Secret, "payments:read");

        Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, merchantImport.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, merchantReport.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, adminReport.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, adminPayments.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, merchantToken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, adminToken.StatusCode);
    }

    private static DateTimeOffset SettledAt => new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static string Charge(string reference, long gross, long fee, string currency = "BRL") =>
        $"{reference},charge,{gross},{fee},{gross - fee},{currency},2026-12-15T12:00:00Z";

    private static string Refund(string reference, long gross, long fee) =>
        $"{reference},refund,{gross},{fee},{-(gross + fee)},BRL,2026-12-15T12:00:00Z";

    private static string File(params string[] lines) => string.Join('\n', [Header, .. lines]);

    private Task<HttpClient> CreateAdminAsync(ApiFactory? factory = null) =>
        CreateClientAsync("finance", AdminScope, factory);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string file, string query = "?provider=fake") =>
        client.PostAsync(
            $"/v1/settlements{query}", new StringContent(file, Encoding.UTF8, "text/csv"), CancellationToken);

    private static async Task<JsonElement> ImportAsync(HttpClient client, params string[] lines)
    {
        using var response = await PostAsync(client, File(lines));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadJsonAsync(response);
        Assert.Equal(
            $"/v1/settlements/{json.GetProperty("id").GetGuid()}/reconciliation", response.Headers.Location!.ToString());
        return json;
    }

    private static Task<JsonElement> GetReportAsync(HttpClient client, JsonElement import) =>
        client.GetFromJsonAsync<JsonElement>(
            $"/v1/settlements/{import.GetProperty("id").GetGuid()}/reconciliation", CancellationToken);

    private static void AssertCounts(
        JsonElement json, int matched = 0, int amountMismatch = 0, int missingInLedger = 0, int alreadySettled = 0) =>
        Assert.Equal(
            (matched, amountMismatch, missingInLedger, alreadySettled),
            (json.GetProperty("matched").GetInt32(), json.GetProperty("amount_mismatch").GetInt32(),
                json.GetProperty("missing_in_ledger").GetInt32(), json.GetProperty("already_settled").GetInt32()));

    private async Task AssertBalancesAsync(long cash, long receivable, long gatewayFees)
    {
        await using var context = CreateContext();
        var balances = new LedgerBalances(context);

        Assert.Equal((cash, receivable, gatewayFees), (
            await balances.GetAsync(AccountKey.Platform(AccountCode.Cash, Currency.BRL), CancellationToken),
            await balances.GetAsync(AccountKey.Platform(AccountCode.GatewayReceivable, Currency.BRL), CancellationToken),
            await balances.GetAsync(AccountKey.Platform(AccountCode.GatewayFeeExpense, Currency.BRL), CancellationToken)));
    }

    private async Task<(Guid Id, string GatewayReference)> AddPaymentAsync(
        long amount, bool succeed = true, DateTimeOffset? succeededAt = null, string provider = "fake")
    {
        var reference = $"ch_{++_references}";
        await using var context = CreateContext();
        var merchant = await context.Merchants.SingleAsync(row => row.Name == "Acme", CancellationToken);
        var payment = Payment.Create(
            merchant, amount, Currency.BRL, "order-1", "tok_success", provider, DateTimeOffset.UtcNow);
        payment.StartProcessing(DateTimeOffset.UtcNow);
        context.Payments.Add(payment);
        await context.SaveChangesAsync(CancellationToken);

        if (succeed)
        {
            await SucceedAsync(payment.Id, reference, succeededAt);
        }

        return (payment.Id, reference);
    }

    private Task SucceedAsync(Guid paymentId, string reference, DateTimeOffset? at = null) =>
        RecordAsync(paymentId, GatewayResult.Approved(reference), at);

    private async Task RecordAsync(Guid paymentId, GatewayResult result, DateTimeOffset? at = null)
    {
        await using var context = CreateContext();
        await new PaymentResults(
                context, new LedgerWriter(context), new FixedTime(at), NullLogger<PaymentResults>.Instance)
            .RecordAsync(paymentId, result, CancellationToken);
    }

    private async Task<string> AddRefundAsync(
        Guid paymentId, long amount, GatewayResult? result = null, DateTimeOffset? succeededAt = null)
    {
        result ??= GatewayResult.Approved($"re_{++_references}");
        await using var context = CreateContext();
        var payment = await context.Payments.SingleAsync(row => row.Id == paymentId, CancellationToken);
        var refund = Domain.Payments.Refund.Create(payment, amount, DateTimeOffset.UtcNow);
        refund.StartProcessing(DateTimeOffset.UtcNow);
        context.Refunds.Add(refund);
        await context.SaveChangesAsync(CancellationToken);
        context.ChangeTracker.Clear();
        await new RefundResults(
                context, new LedgerWriter(context), new FixedTime(succeededAt), NullLogger<RefundResults>.Instance)
            .RecordAsync(refund.Id, result, CancellationToken);
        return result.GatewayReference!;
    }

    private sealed class FixedTime(DateTimeOffset? now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now ?? DateTimeOffset.UtcNow;
    }
}
