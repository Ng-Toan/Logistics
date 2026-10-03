using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TripAssignmentConfiguration : IEntityTypeConfiguration<TripAssignment>
{
    public void Configure(EntityTypeBuilder<TripAssignment> builder)
    {
        builder.ToTable("trip_assignments", table =>
        {
            table.HasCheckConstraint("ck_assignment_end", "(((is_current = true) AND (ended_at IS NULL) AND (unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((is_current = false) AND (ended_at IS NOT NULL) AND (ended_at >= assigned_at) AND (((unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((unassigned_at IS NOT NULL) AND (unassigned_at >= assigned_at) AND (length(TRIM(BOTH FROM unassignment_reason)) > 0)))))");
            table.HasCheckConstraint("ck_assignment_start", "((started_at IS NULL) OR (started_at >= assigned_at))");
            table.HasCheckConstraint("trip_assignments_approved_distance_km_check", "((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric))");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_assignments_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_assignment_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.AssignmentOfferId)
            .HasColumnName("assignment_offer_id");

        builder.Property(e => e.AssignedAt)
            .HasColumnName("assigned_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.StartedAt)
            .HasColumnName("started_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.EndedAt)
            .HasColumnName("ended_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.UnassignedAt)
            .HasColumnName("unassigned_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.UnassignmentReason)
            .HasColumnName("unassignment_reason")
            .HasColumnType("text");

        builder.Property(e => e.IsCurrent)
            .HasColumnName("is_current")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.ApprovedDistanceKm)
            .HasColumnName("approved_distance_km")
            .HasPrecision(12, 3);

        builder.HasIndex(e => e.AssignmentOfferId, "trip_assignments_assignment_offer_id_key")
            .HasDatabaseName("trip_assignments_assignment_offer_id_key")
            .IsUnique();

        builder.HasIndex(e => new { e.DriverId, e.IsCurrent, e.AssignedAt }, "ix_driver_current_assignment")
            .HasDatabaseName("ix_driver_current_assignment");

        builder.HasIndex(e => e.TripId, "ux_trip_current_assignment")
            .HasDatabaseName("ux_trip_current_assignment")
            .IsUnique()
            .HasFilter("is_current");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("trip_assignments_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("trip_assignments_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.AssignmentOffer)
            .WithOne()
            .HasForeignKey<TripAssignment>(e => e.AssignmentOfferId)
            .HasConstraintName("trip_assignments_assignment_offer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
