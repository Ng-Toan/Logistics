using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class RoutePlanStopConfiguration : IEntityTypeConfiguration<RoutePlanStop>
{
    public void Configure(EntityTypeBuilder<RoutePlanStop> builder)
    {
        builder.ToTable("route_plan_stops", table =>
        {
            table.HasCheckConstraint("route_plan_stops_distance_from_previous_km_check", "((distance_from_previous_km IS NULL) OR (distance_from_previous_km >= (0)::numeric))");
            table.HasCheckConstraint("route_plan_stops_duration_from_previous_minutes_check", "((duration_from_previous_minutes IS NULL) OR (duration_from_previous_minutes >= 0))");
            table.HasCheckConstraint("route_plan_stops_sequence_number_check", "(sequence_number > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("route_plan_stops_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("route_plan_stop_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.RoutePlanId)
            .HasColumnName("route_plan_id");

        builder.Property(e => e.TripStopId)
            .HasColumnName("trip_stop_id");

        builder.Property(e => e.SequenceNumber)
            .HasColumnName("sequence_number");

        builder.Property(e => e.EstimatedArrivalAt)
            .HasColumnName("estimated_arrival_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.DistanceFromPreviousKm)
            .HasColumnName("distance_from_previous_km")
            .HasPrecision(12, 3);

        builder.Property(e => e.DurationFromPreviousMinutes)
            .HasColumnName("duration_from_previous_minutes");

        builder.HasIndex(e => new { e.RoutePlanId, e.SequenceNumber }, "uq_route_sequence")
            .HasDatabaseName("uq_route_sequence")
            .IsUnique();

        builder.HasIndex(e => new { e.RoutePlanId, e.TripStopId }, "uq_route_stop")
            .HasDatabaseName("uq_route_stop")
            .IsUnique();

        builder.HasOne(e => e.RoutePlan)
            .WithMany()
            .HasForeignKey(e => e.RoutePlanId)
            .HasConstraintName("route_plan_stops_route_plan_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.TripStop)
            .WithMany()
            .HasForeignKey(e => e.TripStopId)
            .HasConstraintName("route_plan_stops_trip_stop_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
