using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class LedgerConfiguration :
    IEntityTypeConfiguration<LedgerAccountRow>,
    IEntityTypeConfiguration<LedgerJournalRow>,
    IEntityTypeConfiguration<LedgerEntryRow>
{
    public void Configure(EntityTypeBuilder<LedgerAccountRow> builder)
    {
        builder.ToTable("ledger_accounts", table =>
        {
            table.HasCheckConstraint("ck_ledger_accounts_code", EnumText<AccountCode>.CheckSql("code"));
            table.HasCheckConstraint("ck_ledger_accounts_type", TypeMatchesCodeSql());
            table.HasCheckConstraint("ck_ledger_accounts_currency", EnumText<Currency>.CheckSql("currency"));
            table.HasCheckConstraint(
                "ck_ledger_accounts_merchant",
                $"(code = '{EnumText<AccountCode>.ToText(AccountCode.MerchantPayable)}') = (merchant_id IS NOT NULL)");
        });

        builder.Property(account => account.Id).ValueGeneratedNever();
        builder.HasOne<Merchant>().WithMany().HasForeignKey(account => account.MerchantId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(account => new { account.Code, account.MerchantId, account.Currency })
            .IsUnique().AreNullsDistinct(false);
    }

    private static string TypeMatchesCodeSql()
    {
        var pairs = Enum.GetValues<AccountCode>().Select(code =>
            $"('{EnumText<AccountCode>.ToText(code)}', '{EnumText<AccountType>.ToText(code.GetAccountType())}')");

        return $"(code, type) IN ({string.Join(", ", pairs)})";
    }

    public void Configure(EntityTypeBuilder<LedgerJournalRow> builder)
    {
        builder.ToTable("ledger_journals", table => table.HasCheckConstraint(
            "ck_ledger_journals_event_type", EnumText<JournalEventType>.CheckSql("event_type")));

        builder.Property(journal => journal.Id).ValueGeneratedNever();
        builder.HasIndex(journal => new { journal.EventType, journal.SourceId }).IsUnique();
        builder.HasMany(journal => journal.Entries).WithOne().HasForeignKey(entry => entry.JournalId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<LedgerEntryRow> builder)
    {
        builder.ToTable("ledger_entries", table =>
        {
            table.HasCheckConstraint("ck_ledger_entries_amount", "amount > 0");
            table.HasCheckConstraint("ck_ledger_entries_direction", EnumText<EntryDirection>.CheckSql("direction"));
        });

        builder.Property(entry => entry.Id).ValueGeneratedNever();

        // Including the currency in the key prevents an entry from using another currency than its account.
        builder.HasOne<LedgerAccountRow>().WithMany()
            .HasForeignKey(entry => new { entry.AccountId, entry.Currency })
            .HasPrincipalKey(account => new { account.Id, account.Currency })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
