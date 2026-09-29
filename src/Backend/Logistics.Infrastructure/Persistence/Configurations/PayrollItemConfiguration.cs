using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PayrollItemConfiguration : IEntityTypeConfiguration<PayrollItem>
{
    public void Configure(EntityTypeBuilder<PayrollItem> builder)
    {
        builder.ToTable("payroll_items", table =>
        {
            table.HasCheckConstraint("ck_payroll_items_total_approved_distance_km_1", "total_approved_distance_km >= 0");
            table.HasCheckConstraint("ck_payroll_items_rate_per_km_2", "rate_per_km >= 0");
            table.HasCheckConstraint("ck_payroll_items_gross_amount_3", "gross_amount >= 0");
            table.HasCheckConstraint("ck_payroll_items_net_amount_4", "net_amount >= 0");
            table.HasCheckConstraint("ck_payroll_items_status_5", "status IN ('DRAFT','APPROVED','PAID')");
            table.HasCheckConstraint("ck_payroll_item_total", "net_amount = gross_amount + adjustment_amount");
            table.HasCheckConstraint("ck_payroll_item_paid", "(status = 'PAID' AND paid_at IS NOT NULL) OR status <> 'PAID'");
        });

        builder.HasKey(e => e.Id)
            .HasName("payroll_items_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payroll_item_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.PayrollPeriodId)
            .HasColumnName("payroll_period_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.TotalApprovedDistanceKm)
            .HasColumnName("total_approved_distance_km")
            .HasPrecision(14, 3)
            .HasDefaultValueSql("0");

        builder.Property(e => e.RatePerKm)
            .HasColumnName("rate_per_km")
            .HasPrecision(18, 2);

        builder.Property(e => e.GrossAmount)
            .HasColumnName("gross_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.AdjustmentAmount)
            .HasColumnName("adjustment_amount")
            .HasPrecision(18, 2)
            .HasDefaultValueSql("0");

        builder.Property(e => e.NetAmount)
            .HasColumnName("net_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<PayrollItemStatus>())
            .HasSentinel((PayrollItemStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.PaidAt)
            .HasColumnName("paid_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.PayrollPeriodId, e.DriverId })
            .HasDatabaseName("uq_payroll_driver")
            .IsUnique();

        builder.HasOne(e => e.PayrollPeriod)
            .WithMany()
            .HasForeignKey(e => e.PayrollPeriodId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
