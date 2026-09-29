using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PaymentTransactionConfiguration : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> builder)
    {
        builder.ToTable("payment_transactions", table =>
        {
            table.HasCheckConstraint("ck_payment_transactions_purpose_1", "purpose IN ('DEPOSIT','FINAL_PAYMENT','ADDITIONAL_FEE')");
            table.HasCheckConstraint("ck_payment_transactions_provider_2", "provider = 'VNPAY_SANDBOX'");
            table.HasCheckConstraint("ck_payment_transactions_status_3", "status IN ('PENDING','PROCESSING','SUCCEEDED','FAILED','CANCELLED')");
            table.HasCheckConstraint("ck_payment_transactions_amount_comparison_status_4", "amount_comparison_status IN ('EXACT','UNDERPAID','OVERPAID')");
            table.HasCheckConstraint("ck_payment_transactions_expected_amount_5", "expected_amount > 0");
            table.HasCheckConstraint("ck_payment_transactions_paid_amount_6", "paid_amount IS NULL OR paid_amount >= 0");
            table.HasCheckConstraint("ck_payment_success", "(status = 'SUCCEEDED' AND paid_amount IS NOT NULL AND paid_at IS NOT NULL AND amount_comparison_status IS NOT NULL) OR status <> 'SUCCEEDED'");
            table.HasCheckConstraint("ck_payment_failure", "status <> 'FAILED' OR length(trim(failure_message)) > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("payment_transactions_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payment_transaction_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.ContractId)
            .HasColumnName("contract_id");

        builder.Property(e => e.Purpose)
            .HasColumnName("purpose")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentPurpose>());

        builder.Property(e => e.Provider)
            .HasColumnName("provider")
            .HasMaxLength(30)
            .IsRequired()
            .HasDefaultValueSql("'VNPAY_SANDBOX'");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<PaymentStatus>())
            .HasSentinel((PaymentStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.AmountComparisonStatus)
            .HasColumnName("amount_comparison_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<AmountComparisonStatus>());

        builder.Property(e => e.ExpectedAmount)
            .HasColumnName("expected_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.PaidAmount)
            .HasColumnName("paid_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.ProviderReference)
            .HasColumnName("provider_reference")
            .HasMaxLength(100);

        builder.Property(e => e.FailureCode)
            .HasColumnName("failure_code")
            .HasMaxLength(50);

        builder.Property(e => e.FailureMessage)
            .HasColumnName("failure_message")
            .HasColumnType("text");

        builder.Property(e => e.PaidAt)
            .HasColumnName("paid_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.Provider, e.ProviderReference })
            .HasDatabaseName("ux_payment_provider_reference")
            .IsUnique()
            .HasFilter("provider_reference IS NOT NULL");

        builder.HasIndex(e => new { e.ContractId, e.Purpose })
            .HasDatabaseName("ux_payment_one_exact_success")
            .IsUnique()
            .HasFilter("status = 'SUCCEEDED' AND amount_comparison_status = 'EXACT'");

        builder.HasIndex(e => new { e.ContractId, e.Purpose, e.Status })
            .HasDatabaseName("ix_payments_contract");

        builder.HasOne(e => e.Contract)
            .WithMany()
            .HasForeignKey(e => e.ContractId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
