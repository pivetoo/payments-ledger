using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("refunds", table =>
        {
            table.HasCheckConstraint("ck_refunds_amount", "amount > 0");
            table.HasCheckConstraint("ck_refunds_status", EnumText<PaymentStatus>.CheckSql("status"));
        });

        builder.Property(refund => refund.Id).ValueGeneratedNever();
        builder.HasOne(refund => refund.Payment).WithMany().HasForeignKey(refund => refund.PaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        // Serves the recovery sweep. It only holds refunds without a final status, so it stays small.
        builder.HasIndex(refund => refund.NextCheckAt).HasFilter("status = 'processing'");

        // Serves the metrics about refunds without a final status.
        builder.HasIndex(refund => new { refund.Status, refund.CreatedAt }).HasFilter("status IN ('pending', 'processing')");

        // Serves the settlement import, which looks refunds up by the gateway's reference.
        builder.HasIndex(refund => refund.GatewayReference);
    }
}
