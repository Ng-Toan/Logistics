using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PayrollSegmentConfiguration : IEntityTypeConfiguration<PayrollSegment>
{
    public void Configure(EntityTypeBuilder<PayrollSegment> builder)
    {
        builder.ToTable("payroll_segments", table =>
        {
            table.HasCheckConstraint("ck_payroll_segment_amount", "(amount = (approved_distance_km * rate_per_km))");
            table.HasCheckConstraint("payroll_segments_amount_check", "(amount >= (0)::numeric)");
            table.HasCheckConstraint("payroll_segments_approved_distance_km_check", "(approved_distance_km >= (0)::numeric)");
            table.HasCheckConstraint("payroll_segments_rate_per_km_check", "(rate_per_km >= (0)::numeric)");
        });

        builder.HasKey(e => e.Id)
            .HasName("payroll_segments_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("payroll_segment_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.PayrollItemId)
            .HasColumnName("payroll_item_id");

        builder.Property(e => e.TripAssignmentId)
            .HasColumnName("trip_assignment_id");

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.ApprovedDistanceKm)
            .HasColumnName("approved_distance_km")
            .HasPrecision(12, 3);

        builder.Property(e => e.RatePerKm)
            .HasColumnName("rate_per_km")
            .HasPrecision(18, 2);

        builder.Property(e => e.Amount)
            .HasColumnName("amount")
            .HasPrecision(18, 2);

        builder.HasIndex(e => e.TripAssignmentId, "payroll_segments_trip_assignment_id_key")
            .HasDatabaseName("payroll_segments_trip_assignment_id_key")
            .IsUnique();

        builder.HasOne(e => e.PayrollItem)
            .WithMany()
            .HasForeignKey(e => e.PayrollItemId)
            .HasConstraintName("payroll_segments_payroll_item_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.TripAssignment)
            .WithOne()
            .HasForeignKey<PayrollSegment>(e => e.TripAssignmentId)
            .HasConstraintName("payroll_segments_trip_assignment_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("payroll_segments_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
