using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class RoutePlanConfiguration : IEntityTypeConfiguration<RoutePlan>
{
    public void Configure(EntityTypeBuilder<RoutePlan> builder)
    {
        builder.ToTable("route_plans", table =>
        {
            table.HasCheckConstraint("route_plans_estimated_duration_minutes_check", "(estimated_duration_minutes >= 0)");
            table.HasCheckConstraint("route_plans_provider_check", "((provider)::text = ANY ((ARRAY['MANUAL'::character varying, 'GOOGLE_ROUTES'::character varying, 'SIMULATION'::character varying])::text[]))");
            table.HasCheckConstraint("route_plans_status_check", "((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'ACTIVE'::character varying, 'SUPERSEDED'::character varying])::text[]))");
            table.HasCheckConstraint("route_plans_total_distance_km_check", "(total_distance_km >= (0)::numeric)");
            table.HasCheckConstraint("route_plans_version_number_check", "(version_number > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("route_plans_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("route_plan_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.VersionNumber)
            .HasColumnName("version_number");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<RoutePlanStatus>())
            .HasSentinel((RoutePlanStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.Provider)
            .HasColumnName("provider")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<RouteProvider>());

        builder.Property(e => e.TotalDistanceKm)
            .HasColumnName("total_distance_km")
            .HasPrecision(12, 3);

        builder.Property(e => e.EstimatedDurationMinutes)
            .HasColumnName("estimated_duration_minutes");

        builder.Property(e => e.RoutePolyline)
            .HasColumnName("route_polyline")
            .HasColumnType("text");

        builder.Property(e => e.Reason)
            .HasColumnName("reason")
            .HasColumnType("text");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.TripId, e.VersionNumber }, "uq_route_version")
            .HasDatabaseName("uq_route_version")
            .IsUnique();

        builder.HasIndex(e => e.TripId, "ux_route_active")
            .HasDatabaseName("ux_route_active")
            .IsUnique()
            .HasFilter("((status)::text = 'ACTIVE'::text)");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("route_plans_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
