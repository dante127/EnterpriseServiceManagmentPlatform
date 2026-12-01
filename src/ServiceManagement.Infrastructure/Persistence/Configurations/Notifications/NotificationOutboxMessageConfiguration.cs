using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ServiceManagement.Domain.Notifications;

namespace ServiceManagement.Infrastructure.Persistence.Configurations.Notifications;

public sealed class NotificationOutboxMessageConfiguration
    : IEntityTypeConfiguration<NotificationOutboxMessage>
{
    public void Configure(EntityTypeBuilder<NotificationOutboxMessage> builder)
    {
        builder.ToTable("NotificationOutbox");

        builder.HasKey(message => message.Id);

        builder.Property(message => message.Title)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(message => message.Message)
            .HasMaxLength(1000)
            .IsRequired();

        builder.Property(message => message.EntityName)
            .HasMaxLength(200);

        builder.Property(message => message.EntityId)
            .HasMaxLength(128);

        builder.Property(message => message.CorrelationId)
            .HasMaxLength(64);

        builder.Property(message => message.LastError)
            .HasMaxLength(1000);

        // The dispatcher scans for unprocessed messages in arrival order, so this is the
        // index that matters: filtered, so it stays small as processed rows accumulate.
        builder.HasIndex(message => message.OccurredAt)
            .HasFilter("[ProcessedAt] IS NULL")
            .HasDatabaseName("IX_NotificationOutbox_Pending");

        builder.HasIndex(message => new { message.ProcessedAt, message.OccurredAt });
    }
}
