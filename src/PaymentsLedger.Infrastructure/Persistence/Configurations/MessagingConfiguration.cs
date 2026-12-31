using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentsLedger.Infrastructure.Messaging;

namespace PaymentsLedger.Infrastructure.Persistence.Configurations;

internal sealed class MessagingConfiguration :
    IEntityTypeConfiguration<OutboxMessage>, IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages");
        builder.Property(message => message.Id).ValueGeneratedNever();

        // Only holds what still has to be published, so it stays small as the table grows.
        builder.HasIndex(message => message.Id).HasFilter("published_at IS NULL")
            .HasDatabaseName("ix_outbox_messages_unpublished");
    }

    public void Configure(EntityTypeBuilder<InboxMessage> builder)
    {
        builder.ToTable("inbox_messages");
        builder.HasKey(message => new { message.Consumer, message.MessageId });
    }
}
