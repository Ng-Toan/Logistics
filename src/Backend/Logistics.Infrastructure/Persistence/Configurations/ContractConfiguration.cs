using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ContractConfiguration : IEntityTypeConfiguration<Contract>
{
    public void Configure(EntityTypeBuilder<Contract> builder)
    {
        builder.ToTable("contracts", table =>
        {
            table.HasCheckConstraint("ck_contract_whole_vnd", "total_amount = trunc(total_amount) AND deposit_amount = trunc(deposit_amount) AND remaining_amount = trunc(remaining_amount)");
            table.HasCheckConstraint("ck_contract_deposit_deadline", "deposit_due_at IS NULL OR (sent_at IS NOT NULL AND deposit_due_at = sent_at + interval '48 hours')");
            table.HasCheckConstraint("ck_contract_accepted_time", "status NOT IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') OR accepted_at IS NOT NULL");
            table.HasCheckConstraint("ck_contract_amounts", "((deposit_amount + remaining_amount) = total_amount)");
            table.HasCheckConstraint("ck_contract_deposit_formula", "deposit_amount = round(total_amount * deposit_percentage / 100, 0)");
            table.HasCheckConstraint("contracts_customer_snapshot_check", "(jsonb_typeof(customer_snapshot) = 'object'::text)");
            table.HasCheckConstraint("contracts_deposit_amount_check", "(deposit_amount >= (0)::numeric)");
            table.HasCheckConstraint("contracts_deposit_percentage_check", "((deposit_percentage > (0)::numeric) AND (deposit_percentage < (100)::numeric))");
            table.HasCheckConstraint("contracts_remaining_amount_check", "(remaining_amount >= (0)::numeric)");
            table.HasCheckConstraint("contracts_status_check", "status IN ('DRAFT','PENDING_CONFIRMATION','ACTIVE','REJECTED','REVISION_REQUESTED','SUPERSEDED','EXPIRED_UNPAID_DEPOSIT')");
            table.HasCheckConstraint("contracts_total_amount_check", "(total_amount >= (0)::numeric)");
            table.HasCheckConstraint("contracts_version_number_check", "(version_number > 0)");
        });

        builder.ConfigureInternalReview();
        builder.Property(e => e.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("contracts_created_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.HasKey(e => e.Id)
            .HasName("contracts_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("contract_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.ContractNumber)
            .HasColumnName("contract_number")
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.QuotationId)
            .HasColumnName("quotation_id");

        builder.Property(e => e.VersionNumber)
            .HasColumnName("version_number");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<ContractStatus>())
            .HasSentinel((ContractStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.CustomerSnapshot)
            .HasColumnName("customer_snapshot")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.TotalAmount)
            .HasColumnName("total_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.DepositPercentage)
            .HasColumnName("deposit_percentage")
            .HasPrecision(5, 2);

        builder.Property(e => e.DepositAmount)
            .HasColumnName("deposit_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.RemainingAmount)
            .HasColumnName("remaining_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.DepositDueAt).HasColumnName("deposit_due_at").HasColumnType("timestamptz");
        builder.Property(e => e.SentAt)
            .HasColumnName("sent_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.AcceptedAt)
            .HasColumnName("accepted_at")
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

        builder.HasIndex(e => e.ContractNumber, "contracts_contract_number_key")
            .HasDatabaseName("contracts_contract_number_key")
            .IsUnique();

        builder.HasAlternateKey(e => new { e.RequestId, e.Id }).HasName("uq_contract_request_id");

        builder.HasIndex(e => new { e.RequestId, e.VersionNumber }, "uq_contract_version")
            .HasDatabaseName("uq_contract_version")
            .IsUnique();

        builder.HasOne(e => e.Request)
            .WithMany()
            .HasForeignKey(e => e.RequestId)
            .HasConstraintName("contracts_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Quotation)
            .WithMany()
            .HasForeignKey(e => e.QuotationId)
            .HasConstraintName("contracts_quotation_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
