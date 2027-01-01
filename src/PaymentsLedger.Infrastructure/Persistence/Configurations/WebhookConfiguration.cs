using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Domain.Webhooks;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class WebhookConfiguration :
    IEntityTypeConfiguration<WebhookEndpoint>, IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookEndpoint> builder)
    {
        builder.ToTable("webhook_endpoints");
        builder.Property(endpoint => endpoint.Id).ValueGeneratedNever();
        builder.Property(endpoint => endpoint.Url).HasMaxLength(WebhookEndpoint.MaxUrlLength);
        builder.HasOne<Merchant>().WithMany().HasForeignKey(endpoint => endpoint.MerchantId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("webhook_deliveries", table =>
        {
            table.HasCheckConstraint("ck_webhook_deliveries_status", EnumText<DeliveryStatus>.CheckSql("status"));
            table.HasCheckConstraint(
                "ck_webhook_deliveries_next_attempt", "(status = 'pending') = (next_attempt_at IS NOT NULL)");
        });

        builder.Property(delivery => delivery.Id).ValueGeneratedNever();
        builder.Property(delivery => delivery.Version).IsRowVersion();
        builder.HasOne(delivery => delivery.Endpoint).WithMany().HasForeignKey(delivery => delivery.EndpointId)
            .OnDelete(DeleteBehavior.Restrict);

        // An event is delivered once to each endpoint, even if its message arrives many times.
        builder.HasIndex(delivery => new { delivery.EndpointId, delivery.EventId }).IsUnique();

        // Serves the dispatcher. It only holds pending deliveries, so it stays small.
        builder.HasIndex(delivery => new { delivery.EndpointId, delivery.NextAttemptAt })
            .HasFilter("status = 'pending'");
    }
}
