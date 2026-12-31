using Microsoft.EntityFrameworkCore;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Infrastructure.Persistence;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Merchant> Merchants => Set<Merchant>();

    public DbSet<LedgerAccountRow> LedgerAccounts => Set<LedgerAccountRow>();

    public DbSet<LedgerJournalRow> LedgerJournals => Set<LedgerJournalRow>();

    public DbSet<LedgerEntryRow> LedgerEntries => Set<LedgerEntryRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentsDbContext).Assembly);

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Currency>().HaveConversion<EnumTextConverter<Currency>>();
        configurationBuilder.Properties<AccountCode>().HaveConversion<EnumTextConverter<AccountCode>>();
        configurationBuilder.Properties<AccountType>().HaveConversion<EnumTextConverter<AccountType>>();
        configurationBuilder.Properties<EntryDirection>().HaveConversion<EnumTextConverter<EntryDirection>>();
        configurationBuilder.Properties<JournalEventType>().HaveConversion<EnumTextConverter<JournalEventType>>();
    }
}
