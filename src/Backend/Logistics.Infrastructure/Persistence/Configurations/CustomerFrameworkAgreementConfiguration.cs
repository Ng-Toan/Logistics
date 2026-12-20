using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerFrameworkAgreementConfiguration : IEntityTypeConfiguration<CustomerFrameworkAgreement>
{
    public void Configure(EntityTypeBuilder<CustomerFrameworkAgreement> builder)
    {
        builder.ToTable("customer_framework_agreements", table =>
        {
            table.HasCheckConstraint(
                "customer_framework_agreements_status_check",
                "status IN ('DRAFT', 'ACTIVE', 'SUSPENDED', 'EXPIRED', 'TERMINATED')");
            table.HasCheckConstraint(
                "customer_framework_agreements_row_version_check",
                "row_version >= 0");
            table.HasCheckConstraint(
                "ck_framework_agreement_window",
                "effective_to > effective_from");
            table.HasCheckConstraint(
                "ck_framework_agreement_status_reason",
                "status NOT IN ('SUSPENDED', 'TERMINATED') OR COALESCE(length(btrim(status_reason)), 0) > 0");
            table.HasCheckConstraint(
                "ck_framework_agreement_activation",
                "status = 'DRAFT' OR (activated_at IS NOT NULL AND activated_by_account_id IS NOT NULL)");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_framework_agreements_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("agreement_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.AgreementNumber)
            .HasColumnName("agreement_number")
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<FrameworkAgreementStatus>())
            .HasSentinel((FrameworkAgreementStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.EffectiveFrom)
            .HasColumnName("effective_from")
            .HasColumnType("timestamptz");

        builder.Property(e => e.EffectiveTo)
            .HasColumnName("effective_to")
            .HasColumnType("timestamptz");

        builder.Property(e => e.DefaultVehicleTypeId)
            .HasColumnName("default_vehicle_type_id");

        builder.Property(e => e.TermsSummary)
            .HasColumnName("terms_summary")
            .HasColumnType("text");

        builder.Property(e => e.ActivatedAt)
            .HasColumnName("activated_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ActivatedByAccountId)
            .HasColumnName("activated_by_account_id");

        builder.Property(e => e.StatusReason)
            .HasColumnName("status_reason")
            .HasColumnType("text");

        builder.Property(e => e.CreatedByAccountId)
            .HasColumnName("created_by_account_id");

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

        builder.HasIndex(e => e.AgreementNumber, "customer_framework_agreements_agreement_number_key")
            .IsUnique();

        builder.HasIndex(e => e.CustomerId, "ux_framework_agreements_active_customer")
            .IsUnique()
            .HasFilter("status = 'ACTIVE'");

        builder.HasIndex(e => new { e.CustomerId, e.Status, e.EffectiveTo }, "ix_framework_agreements_customer_status")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.Customer)
            .WithMany()
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("customer_framework_agreements_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.DefaultVehicleType)
            .WithMany()
            .HasForeignKey(e => e.DefaultVehicleTypeId)
            .HasConstraintName("customer_framework_agreements_default_vehicle_type_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(e => e.ActivatedByAccountId)
            .HasConstraintName("customer_framework_agreements_activated_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("customer_framework_agreements_created_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
