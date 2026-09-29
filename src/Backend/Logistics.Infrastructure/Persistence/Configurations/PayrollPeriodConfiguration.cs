using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PayrollPeriodConfiguration : IEntityTypeConfiguration<PayrollPeriod>
{
    public void Configure(EntityTypeBuilder<PayrollPeriod> builder)
    {
        builder.ToTable("payroll_periods", table =>
        {
            table.HasCheckConstraint("ck_payroll_periods_period_end_1", "period_end >= period_start");
            table.HasCheckConstraint("ck_payroll_periods_status_2", "status IN ('DRAFT','CALCULATED','APPROVED','PAID')");
        });

        builder.HasKey(e => e.Id)
            .HasName("payroll_periods_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payroll_period_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.PeriodCode)
            .HasColumnName("period_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.PeriodStart)
            .HasColumnName("period_start")
            .HasColumnType("date");

        builder.Property(e => e.PeriodEnd)
            .HasColumnName("period_end")
            .HasColumnType("date");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<PayrollPeriodStatus>())
            .HasSentinel((PayrollPeriodStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.CalculatedAt)
            .HasColumnName("calculated_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ApprovedAt)
            .HasColumnName("approved_at")
            .HasColumnType("timestamptz");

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

        builder.HasIndex(e => e.PeriodCode)
            .HasDatabaseName("ux_payroll_periods_period_code")
            .IsUnique();

        builder.HasIndex(e => new { e.PeriodStart, e.PeriodEnd })
            .HasDatabaseName("ux_payroll_period_range")
            .IsUnique();
    }
}
