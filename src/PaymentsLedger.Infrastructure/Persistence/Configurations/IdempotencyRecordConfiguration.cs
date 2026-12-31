using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Merchants;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("idempotency_keys");
        builder.HasKey(record => new { record.MerchantId, record.Key });
        builder.HasOne<Merchant>().WithMany().HasForeignKey(record => record.MerchantId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(record => record.ExpiresAt);
    }
}
