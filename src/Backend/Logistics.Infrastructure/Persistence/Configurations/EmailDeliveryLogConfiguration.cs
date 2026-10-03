using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class EmailDeliveryLogConfiguration : IEntityTypeConfiguration<EmailDeliveryLog>
{
    public void Configure(EntityTypeBuilder<EmailDeliveryLog> builder)
    {
        builder.ToTable("email_delivery_logs", table =>
        {
            table.HasCheckConstraint("ck_email_delivery_reference", "(((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))");
            table.HasCheckConstraint("ck_email_delivery_result", "((((status)::text = 'SENT'::text) AND (sent_at IS NOT NULL) AND (error_message IS NULL)) OR (((status)::text = 'FAILED'::text) AND (length(TRIM(BOTH FROM error_message)) > 0)) OR ((status)::text = 'PENDING'::text))");
            table.HasCheckConstraint("email_delivery_logs_attempt_count_check", "(attempt_count >= 0)");
            table.HasCheckConstraint("email_delivery_logs_email_type_check", "((email_type)::text = ANY ((ARRAY['EMAIL_VERIFICATION'::character varying, 'QUOTATION'::character varying, 'CONTRACT'::character varying, 'PAYMENT'::character varying, 'TRIP_UPDATE'::character varying, 'SYSTEM'::character varying])::text[]))");
            table.HasCheckConstraint("email_delivery_logs_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'SENT'::character varying, 'FAILED'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("email_delivery_logs_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("email_delivery_log_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.EmailType)
            .HasColumnName("email_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<EmailType>());

        builder.Property(e => e.RecipientEmail)
            .HasColumnName("recipient_email")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.TemplateName)
            .HasColumnName("template_name")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(e => e.RelatedEntityType)
            .HasColumnName("related_entity_type")
            .HasMaxLength(50);

        builder.Property(e => e.RelatedEntityId)
            .HasColumnName("related_entity_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<EmailDeliveryStatus>())
            .HasSentinel((EmailDeliveryStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.AttemptCount)
            .HasColumnName("attempt_count")
            .HasDefaultValueSql("0");

        builder.Property(e => e.ProviderMessageId)
            .HasColumnName("provider_message_id")
            .HasMaxLength(200);

        builder.Property(e => e.ErrorMessage)
            .HasColumnName("error_message")
            .HasColumnType("text");

        builder.Property(e => e.SentAt)
            .HasColumnName("sent_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");


        builder.HasOne(e => e.Customer)
            .WithMany()
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("email_delivery_logs_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
