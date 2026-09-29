using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PaymentCallbackLogConfiguration : IEntityTypeConfiguration<PaymentCallbackLog>
{
    public void Configure(EntityTypeBuilder<PaymentCallbackLog> builder)
    {
        builder.ToTable("payment_callback_logs", table =>
        {
            table.HasCheckConstraint("ck_payment_callback_logs_callback_type_1", "callback_type IN ('RETURN_URL','IPN')");
            table.HasCheckConstraint("ck_payment_callback_logs_processing_status_2", "processing_status IN ('RECEIVED','PROCESSED','REJECTED','FAILED')");
        });

        builder.HasKey(e => e.Id)
            .HasName("payment_callback_logs_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payment_callback_log_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.PaymentTransactionId)
            .HasColumnName("payment_transaction_id");

        builder.Property(e => e.CallbackType)
            .HasColumnName("callback_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentCallbackType>());

        builder.Property(e => e.ProviderEventKey)
            .HasColumnName("provider_event_key")
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(e => e.RawPayload)
            .HasColumnName("raw_payload")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.IsSignatureValid)
            .HasColumnName("is_signature_valid");

        builder.Property(e => e.IsDuplicate)
            .HasColumnName("is_duplicate")
            .HasSentinel(false)
            .HasDefaultValueSql("false");

        builder.Property(e => e.ProcessingStatus)
            .HasColumnName("processing_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentCallbackProcessingStatus>());

        builder.Property(e => e.ErrorMessage)
            .HasColumnName("error_message")
            .HasColumnType("text");

        builder.Property(e => e.ReceivedAt)
            .HasColumnName("received_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.ProcessedAt)
            .HasColumnName("processed_at")
            .HasColumnType("timestamptz");

        builder.HasIndex(e => new { e.CallbackType, e.ProviderEventKey })
            .HasDatabaseName("uq_payment_callback_event")
            .IsUnique();

        builder.HasOne(e => e.PaymentTransaction)
            .WithMany()
            .HasForeignKey(e => e.PaymentTransactionId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
