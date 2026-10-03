using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications", table =>
        {
            table.HasCheckConstraint("ck_notification_read", "(((NOT is_read) AND (read_at IS NULL)) OR (is_read AND (read_at >= created_at)))");
            table.HasCheckConstraint("ck_notification_reference", "(((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))");
            table.HasCheckConstraint("notifications_message_check", "(length(TRIM(BOTH FROM message)) > 0)");
            table.HasCheckConstraint("notifications_notification_type_check", "((notification_type)::text = ANY ((ARRAY['ACCOUNT'::character varying, 'ASSIGNMENT'::character varying, 'SCHEDULE'::character varying, 'TRIP'::character varying, 'INCIDENT'::character varying, 'PAYMENT'::character varying, 'SYSTEM'::character varying])::text[]))");
            table.HasCheckConstraint("notifications_title_check", "(length(TRIM(BOTH FROM title)) > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("notifications_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("notification_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.AccountId)
            .HasColumnName("account_id");

        builder.Property(e => e.NotificationType)
            .HasColumnName("notification_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<NotificationType>());

        builder.Property(e => e.Title)
            .HasColumnName("title")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.Message)
            .HasColumnName("message")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.RelatedEntityType)
            .HasColumnName("related_entity_type")
            .HasMaxLength(50);

        builder.Property(e => e.RelatedEntityId)
            .HasColumnName("related_entity_id");

        builder.Property(e => e.IsRead)
            .HasColumnName("is_read")
            .HasSentinel(false)
            .HasDefaultValueSql("false");

        builder.Property(e => e.ReadAt)
            .HasColumnName("read_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.AccountId, e.CreatedAt }, "ix_notifications_unread")
            .HasDatabaseName("ix_notifications_unread")
            .IsDescending(false, true)
            .HasFilter("(NOT is_read)");

        builder.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.AccountId)
            .HasConstraintName("notifications_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
