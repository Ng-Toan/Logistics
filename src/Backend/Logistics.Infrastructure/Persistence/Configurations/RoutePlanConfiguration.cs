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
            table.HasCheckConstraint("ck_route_plans_version_number_1", "version_number > 0");
            table.HasCheckConstraint("ck_route_plans_status_2", "status IN ('DRAFT','ACTIVE','SUPERSEDED')");
            table.HasCheckConstraint("ck_route_plans_provider_3", "provider IN ('MANUAL','GOOGLE_ROUTES','SIMULATION')");
            table.HasCheckConstraint("ck_route_plans_total_distance_km_4", "total_distance_km >= 0");
            table.HasCheckConstraint("ck_route_plans_estimated_duration_minutes_5", "estimated_duration_minutes >= 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("route_plans_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("route_plan_id")
            .ValueGeneratedOnAdd();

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

        builder.HasIndex(e => new { e.TripId, e.VersionNumber })
            .HasDatabaseName("uq_route_version")
            .IsUnique();

        builder.HasIndex(e => e.TripId)
            .HasDatabaseName("ux_route_active")
            .IsUnique()
            .HasFilter("status = 'ACTIVE'");

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<RoutePlan>(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
