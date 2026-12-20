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
            table.HasCheckConstraint("ck_payment_gateway_context", "merchant_reference IS NULL OR (gateway_created_at IS NOT NULL AND gateway_expires_at > gateway_created_at AND gateway_ip IS NOT NULL AND payment_url IS NOT NULL)");
            table.HasCheckConstraint("ck_payment_failure", "(((status)::text <> 'FAILED'::text) OR (length(TRIM(BOTH FROM failure_message)) > 0))");
            table.HasCheckConstraint("ck_payment_success", "status <> 'SUCCESS' OR (paid_amount IS NOT NULL AND paid_amount = expected_amount AND paid_at IS NOT NULL AND amount_comparison_status IS NOT NULL AND amount_comparison_status = 'EXACT' AND (provider = 'MANUAL' OR NULLIF(trim(provider_reference),'') IS NOT NULL))");
            table.HasCheckConstraint("payment_transactions_amount_comparison_status_check", "((amount_comparison_status IS NULL) OR ((amount_comparison_status)::text = 'EXACT'::text))");
            table.HasCheckConstraint("payment_transactions_expected_amount_check", "(expected_amount > (0)::numeric)");
            table.HasCheckConstraint("payment_transactions_paid_amount_check", "((paid_amount IS NULL) OR (paid_amount >= (0)::numeric))");
            table.HasCheckConstraint("payment_transactions_provider_check", "(provider = 'VNPAY_SANDBOX' AND confirmed_by_account_id IS NULL AND command_id IS NULL) OR (provider = 'MANUAL' AND purpose = 'FINAL_PAYMENT' AND status = 'SUCCESS' AND confirmed_by_account_id IS NOT NULL AND command_id IS NOT NULL AND provider_reference IS NULL AND merchant_reference IS NULL AND payment_url IS NULL)");
            table.HasCheckConstraint("payment_transactions_purpose_check", "((purpose)::text = ANY ((ARRAY['DEPOSIT'::character varying, 'FINAL_PAYMENT'::character varying])::text[]))");
            table.HasCheckConstraint("payment_transactions_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'SUCCESS'::character varying, 'FAILED'::character varying, 'EXPIRED'::character varying])::text[]))");
            table.HasCheckConstraint("ck_payment_target_xor", "(contract_id IS NOT NULL AND request_id IS NULL) OR (contract_id IS NULL AND request_id IS NOT NULL AND purpose = 'FINAL_PAYMENT')");
        });

        builder.HasKey(e => e.Id)
            .HasName("payment_transactions_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payment_transaction_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.ConfirmedByAccountId).HasColumnName("confirmed_by_account_id");
        builder.Property(e => e.CollectionRequestedBy).HasColumnName("collection_requested_by");
        builder.Property(e => e.CommandId).HasColumnName("command_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.ConfirmedByAccountId)
            .HasConstraintName("payment_transactions_confirmed_by_account_id_fkey").OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CollectionRequestedBy)
            .HasConstraintName("payment_transactions_collection_requested_by_fkey").OnDelete(DeleteBehavior.NoAction);
        builder.HasIndex(e => e.CommandId).IsUnique().HasDatabaseName("uq_final_command").HasFilter("command_id IS NOT NULL");
        builder.HasIndex(e => e.ContractId, "uq_final_pending").IsUnique().HasFilter("purpose='FINAL_PAYMENT' AND status='PENDING'");

        builder.Property(e => e.ContractId)
            .HasColumnName("contract_id");

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.HasIndex(e => new { e.RequestId, e.Purpose }, "ux_payment_request_one_exact_success")
            .HasDatabaseName("ux_payment_request_one_exact_success")
            .IsUnique()
            .HasFilter("request_id IS NOT NULL AND status = 'SUCCESS' AND amount_comparison_status = 'EXACT'");

        builder.HasIndex(e => e.RequestId, "uq_final_pending_request")
            .HasDatabaseName("uq_final_pending_request")
            .IsUnique()
            .HasFilter("request_id IS NOT NULL AND purpose = 'FINAL_PAYMENT' AND status = 'PENDING'");

        builder.HasIndex(e => new { e.RequestId, e.Purpose, e.Status }, "ix_payments_request")
            .HasDatabaseName("ix_payments_request")
            .HasFilter("request_id IS NOT NULL");

        builder.HasOne(e => e.Request)
            .WithMany()
            .HasForeignKey(e => e.RequestId)
            .HasConstraintName("payment_transactions_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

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

        builder.Property(e => e.MerchantReference).HasColumnName("merchant_reference").HasMaxLength(100);
        builder.Property(e => e.GatewayCreatedAt).HasColumnName("gateway_created_at").HasColumnType("timestamptz");
        builder.Property(e => e.GatewayExpiresAt).HasColumnName("gateway_expires_at").HasColumnType("timestamptz");
        builder.Property(e => e.GatewayIp).HasColumnName("gateway_ip").HasMaxLength(45);
        builder.Property(e => e.PaymentUrl).HasColumnName("payment_url").HasColumnType("text");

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
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => new { e.ContractId, e.Purpose, e.Status }, "ix_payments_contract")
            .HasDatabaseName("ix_payments_contract");

        builder.HasIndex(e => e.MerchantReference, "uq_payment_merchant_reference")
            .IsUnique().HasFilter("merchant_reference IS NOT NULL");
        builder.HasIndex(e => e.ContractId, "uq_payment_one_pending_deposit")
            .IsUnique().HasFilter("purpose='DEPOSIT' AND status='PENDING'");

        builder.HasIndex(e => new { e.ContractId, e.Purpose }, "ux_payment_one_exact_success")
            .HasDatabaseName("ux_payment_one_exact_success")
            .IsUnique()
            .HasFilter("(((status)::text = 'SUCCESS'::text) AND ((amount_comparison_status)::text = 'EXACT'::text))");

        builder.HasIndex(e => new { e.Provider, e.ProviderReference }, "ux_payment_provider_reference")
            .HasDatabaseName("ux_payment_provider_reference")
            .IsUnique()
            .HasFilter("(provider_reference IS NOT NULL)");

        builder.HasOne(e => e.Contract)
            .WithMany()
            .HasForeignKey(e => e.ContractId)
            .HasConstraintName("payment_transactions_contract_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
