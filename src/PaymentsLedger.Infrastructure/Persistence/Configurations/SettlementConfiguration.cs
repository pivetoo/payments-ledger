using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Settlements;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class SettlementConfiguration :
    IEntityTypeConfiguration<Settlement>, IEntityTypeConfiguration<SettlementLine>
{
    public void Configure(EntityTypeBuilder<Settlement> builder)
    {
        builder.ToTable("settlements");
        builder.Property(settlement => settlement.Id).ValueGeneratedNever();
        builder.HasIndex(settlement => settlement.FileHash).IsUnique();
        builder.HasMany(settlement => settlement.Lines).WithOne().HasForeignKey(line => line.SettlementId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<SettlementLine> builder)
    {
        builder.ToTable("settlement_lines", table =>
        {
            table.HasCheckConstraint("ck_settlement_lines_type", EnumText<SettlementLineType>.CheckSql("type"));
            table.HasCheckConstraint("ck_settlement_lines_result", EnumText<SettlementResult>.CheckSql("result"));
            table.HasCheckConstraint("ck_settlement_lines_currency", EnumText<Currency>.CheckSql("currency"));
            table.HasCheckConstraint("ck_settlement_lines_amounts", "gross_amount >= 0 AND fee_amount >= 0");
            table.HasCheckConstraint(
                "ck_settlement_lines_net",
                "net_amount = CASE type WHEN 'charge' THEN gross_amount - fee_amount "
                + "ELSE -(gross_amount + fee_amount) END");
        });

        builder.Property(line => line.Id).ValueGeneratedNever();
        builder.HasIndex(line => new { line.SettlementId, line.LineNumber }).IsUnique();

        // Both serve the search for operations that are in no file.
        builder.HasIndex(line => line.OperationId);
        builder.HasIndex(line => line.GatewayReference).HasFilter("operation_id IS NULL");

        // Serves the lines that each import evaluates again.
        builder.HasIndex(line => line.Result).HasFilter("result = 'missing_in_ledger'");
    }
}
