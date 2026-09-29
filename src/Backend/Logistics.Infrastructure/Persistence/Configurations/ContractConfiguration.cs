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
            table.HasCheckConstraint("ck_contracts_version_number_1", "version_number > 0");
            table.HasCheckConstraint("ck_contracts_status_2", "status IN ('DRAFT','SENT','ACCEPTED','REJECTED','REVISION_REQUESTED','AWAITING_DEPOSIT','ACTIVE','COMPLETED')");
            table.HasCheckConstraint("ck_contracts_customer_snapshot_3", "jsonb_typeof(customer_snapshot) = 'object'");
            table.HasCheckConstraint("ck_contracts_total_amount_4", "total_amount >= 0");
            table.HasCheckConstraint("ck_contracts_deposit_percentage_5", "deposit_percentage > 0 AND deposit_percentage < 100");
            table.HasCheckConstraint("ck_contracts_deposit_amount_6", "deposit_amount >= 0");
            table.HasCheckConstraint("ck_contracts_remaining_amount_7", "remaining_amount >= 0");
            table.HasCheckConstraint("ck_contract_amounts", "deposit_amount + remaining_amount = total_amount");
            table.HasCheckConstraint("ck_contract_deposit_formula", "deposit_amount = round(total_amount * deposit_percentage / 100.0, 2)");
            table.HasCheckConstraint("ck_contract_accepted_time", "(status IN ('ACCEPTED','AWAITING_DEPOSIT','ACTIVE','COMPLETED') AND accepted_at IS NOT NULL) OR (status NOT IN ('ACCEPTED','AWAITING_DEPOSIT','ACTIVE','COMPLETED'))");
        });

        builder.HasKey(e => e.Id)
            .HasName("contracts_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("contract_id")
            .ValueGeneratedOnAdd();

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

        builder.Property(e => e.SentAt)
            .HasColumnName("sent_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.AcceptedAt)
            .HasColumnName("accepted_at")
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

        builder.HasIndex(e => e.ContractNumber)
            .HasDatabaseName("ux_contracts_contract_number")
            .IsUnique();

        builder.HasIndex(e => e.QuotationId)
            .HasDatabaseName("ux_contracts_quotation_id")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.VersionNumber })
            .HasDatabaseName("uq_contract_version")
            .IsUnique();

        builder.HasOne(e => e.Request)
            .WithMany()
            .HasForeignKey(e => e.RequestId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Quotation)
            .WithOne()
            .HasForeignKey<Contract>(e => e.QuotationId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
