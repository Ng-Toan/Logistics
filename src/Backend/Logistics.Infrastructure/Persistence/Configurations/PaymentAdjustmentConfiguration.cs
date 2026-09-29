using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PaymentAdjustmentConfiguration : IEntityTypeConfiguration<PaymentAdjustment>
{
    public void Configure(EntityTypeBuilder<PaymentAdjustment> builder)
    {
        builder.ToTable("payment_adjustments", table =>
        {
            table.HasCheckConstraint("ck_payment_adjustments_adjustment_type_1", "adjustment_type IN ('UNDERPAYMENT','OVERPAYMENT','REFUND','MANUAL_CORRECTION')");
            table.HasCheckConstraint("ck_payment_adjustments_status_2", "status IN ('PENDING','RESOLVED','REJECTED')");
            table.HasCheckConstraint("ck_payment_adjustments_amount_3", "amount > 0");
            table.HasCheckConstraint("ck_payment_adjustments_reason_4", "length(trim(reason)) > 0");
            table.HasCheckConstraint("ck_payment_adjustment_resolution", "(status = 'PENDING' AND resolved_at IS NULL) OR (status IN ('RESOLVED','REJECTED') AND resolved_at IS NOT NULL AND length(trim(resolution_note)) > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("payment_adjustments_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payment_adjustment_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.PaymentTransactionId)
            .HasColumnName("payment_transaction_id");

        builder.Property(e => e.AdjustmentType)
            .HasColumnName("adjustment_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentAdjustmentType>());

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentAdjustmentStatus>())
            .HasSentinel((PaymentAdjustmentStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.Amount)
            .HasColumnName("amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.Reason)
            .HasColumnName("reason")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.ResolutionNote)
            .HasColumnName("resolution_note")
            .HasColumnType("text");

        builder.Property(e => e.ResolvedAt)
            .HasColumnName("resolved_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasOne(e => e.PaymentTransaction)
            .WithMany()
            .HasForeignKey(e => e.PaymentTransactionId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
