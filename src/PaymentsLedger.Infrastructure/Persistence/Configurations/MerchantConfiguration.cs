using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class MerchantConfiguration : IEntityTypeConfiguration<Merchant>
{
    public void Configure(EntityTypeBuilder<Merchant> builder)
    {
        builder.ToTable("merchants", table => table.HasCheckConstraint(
            "ck_merchants_fee_bps", $"fee_bps BETWEEN 0 AND {PlatformFee.MaxBasisPoints}"));

        builder.Property(merchant => merchant.Id).ValueGeneratedNever();
    }
}
