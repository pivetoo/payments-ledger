using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;
using PaymentsLedger.Domain.Settlements;
using PaymentsLedger.Domain.Webhooks;
using PaymentsLedger.Infrastructure.Messaging;

namespace PaymentsLedger.Infrastructure.Persistence;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Merchant> Merchants => Set<Merchant>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<Refund> Refunds => Set<Refund>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    public DbSet<WebhookEndpoint> WebhookEndpoints => Set<WebhookEndpoint>();

    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();

    public DbSet<Settlement> Settlements => Set<Settlement>();

    public DbSet<SettlementLine> SettlementLines => Set<SettlementLine>();

    public DbSet<LedgerAccountRow> LedgerAccounts => Set<LedgerAccountRow>();

    public DbSet<LedgerJournalRow> LedgerJournals => Set<LedgerJournalRow>();

    public DbSet<LedgerEntryRow> LedgerEntries => Set<LedgerEntryRow>();

    /// <summary>Settings that shape the model. Every place that builds a context must use them.</summary>
    public static void ConfigureModel(DbContextOptionsBuilder options) =>
        options.UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentsDbContext).Assembly);

        modelBuilder.UseOpenIddict();
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreApplication>().ToTable("openiddict_applications");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreAuthorization>().ToTable("openiddict_authorizations");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreScope>().ToTable("openiddict_scopes");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreToken>().ToTable("openiddict_tokens");
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Currency>().HaveConversion<EnumTextConverter<Currency>>();
        configurationBuilder.Properties<PaymentStatus>().HaveConversion<EnumTextConverter<PaymentStatus>>();
        configurationBuilder.Properties<DeliveryStatus>().HaveConversion<EnumTextConverter<DeliveryStatus>>();
        configurationBuilder.Properties<SettlementLineType>().HaveConversion<EnumTextConverter<SettlementLineType>>();
        configurationBuilder.Properties<SettlementResult>().HaveConversion<EnumTextConverter<SettlementResult>>();
        configurationBuilder.Properties<AccountCode>().HaveConversion<EnumTextConverter<AccountCode>>();
        configurationBuilder.Properties<AccountType>().HaveConversion<EnumTextConverter<AccountType>>();
        configurationBuilder.Properties<EntryDirection>().HaveConversion<EnumTextConverter<EntryDirection>>();
        configurationBuilder.Properties<JournalEventType>().HaveConversion<EnumTextConverter<JournalEventType>>();
    }
}
