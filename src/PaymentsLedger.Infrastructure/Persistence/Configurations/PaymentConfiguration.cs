using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("payments", table =>
        {
            table.HasCheckConstraint("ck_payments_amount", "amount > 0");
            table.HasCheckConstraint("ck_payments_fee_amount", "fee_amount BETWEEN 0 AND amount");
            table.HasCheckConstraint(
                "ck_payments_refunds",
                "refunded_amount >= 0 AND refund_reserved_amount >= 0 "
                + "AND refunded_amount + refund_reserved_amount <= amount");
            table.HasCheckConstraint("ck_payments_currency", EnumText<Currency>.CheckSql("currency"));
            table.HasCheckConstraint("ck_payments_status", EnumText<PaymentStatus>.CheckSql("status"));
        });

        builder.Property(payment => payment.Id).ValueGeneratedNever();
        builder.HasOne<Merchant>().WithMany().HasForeignKey(payment => payment.MerchantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(payment => new { payment.Provider, payment.GatewayReference }).IsUnique();

        // Serves the recovery sweep. It only holds payments without a final status, so it stays small.
        builder.HasIndex(payment => payment.NextCheckAt).HasFilter("status = 'processing'");

        // Serves the metrics about payments without a final status.
        builder.HasIndex(payment => new { payment.Status, payment.CreatedAt }).HasFilter("status IN ('pending', 'processing')");

        // Serves the merchant's list, newest first.
        builder.HasIndex(payment => new { payment.MerchantId, payment.Id });
    }
}
