using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TripConfiguration : IEntityTypeConfiguration<Trip>
{
    public void Configure(EntityTypeBuilder<Trip> builder)
    {
        builder.Property(e => e.ExecutionStartAt).HasColumnName("execution_start_at").HasColumnType("timestamptz");
        builder.Property(e => e.ExecutionCompletionAt).HasColumnName("execution_completion_at").HasColumnType("timestamptz");
        builder.Property(e => e.OccupiedUntil).HasColumnName("occupied_until").HasColumnType("timestamptz");
        builder.Property(e => e.PlanningBasis).HasColumnName("planning_basis").HasMaxLength(64);
        builder.Property(e => e.PlanningSnapshot).HasColumnName("planning_snapshot").HasColumnType("jsonb");
        builder.ToTable("trips", table =>
        {
            table.HasCheckConstraint("ck_trip_explicit_plan", "(execution_start_at IS NULL AND execution_completion_at IS NULL AND occupied_until IS NULL AND planning_basis IS NULL AND planning_snapshot IS NULL AND planning_policy_version IS NULL) OR (execution_start_at IS NOT NULL AND execution_completion_at IS NOT NULL AND occupied_until IS NOT NULL AND execution_completion_at>execution_start_at AND planning_basis IS NOT NULL AND planning_snapshot IS NOT NULL AND planning_policy_version IS NOT NULL AND ((planning_policy_version=1 AND occupied_until=execution_completion_at+INTERVAL '60 minutes') OR (planning_policy_version=2 AND occupied_until=execution_completion_at+INTERVAL '30 minutes')))");
            table.HasCheckConstraint("ck_trip_depot_return", "(depot_return_started_at IS NULL AND depot_return_driver_id IS NULL AND depot_return_estimated_at IS NULL AND depot_returned_at IS NULL AND depot_latitude IS NULL AND depot_longitude IS NULL AND depot_location_source IS NULL AND depot_return_route_seconds IS NULL) OR (depot_return_started_at IS NOT NULL AND depot_return_driver_id IS NOT NULL AND work_completed_at IS NOT NULL AND depot_return_started_at>=work_completed_at AND depot_return_estimated_at IS NOT NULL AND depot_return_route_seconds IS NOT NULL AND depot_return_route_seconds>=0 AND depot_return_route_seconds<'Infinity'::double precision AND depot_return_estimated_at=depot_return_started_at+make_interval(secs=>depot_return_route_seconds) AND (depot_returned_at IS NULL OR depot_returned_at>=depot_return_started_at) AND depot_latitude IS NOT NULL AND depot_latitude BETWEEN -90 AND 90 AND depot_longitude IS NOT NULL AND depot_longitude BETWEEN -180 AND 180 AND NOT(depot_latitude=0 AND depot_longitude=0) AND depot_location_source IS NOT NULL AND length(btrim(depot_location_source))>0)");
            table.HasCheckConstraint("ck_execution_work_time", "work_completed_at IS NULL OR (actual_start_at IS NOT NULL AND customer_completed_at IS NOT NULL AND work_completed_at>=customer_completed_at AND customer_completed_at>=actual_start_at)");
            table.HasCheckConstraint("ck_trip_actual_time", "((completed_at IS NULL) OR ((actual_start_at IS NOT NULL) AND (completed_at >= actual_start_at)))");
            table.HasCheckConstraint("ck_trip_planned_time", "((planned_end_at IS NULL) OR (planned_end_at > planned_start_at))");
            table.HasCheckConstraint("trips_actual_distance_km_check", "((actual_distance_km IS NULL) OR (actual_distance_km >= (0)::numeric))");
            table.HasCheckConstraint("trips_planned_distance_km_check", "((planned_distance_km IS NULL) OR (planned_distance_km >= (0)::numeric))");
            table.HasCheckConstraint("trips_status_check", "((status)::text = ANY ((ARRAY['WAITING_ASSIGNMENT'::character varying, 'ASSIGNED'::character varying, 'IN_PROGRESS'::character varying, 'PAUSED'::character varying, 'AWAITING_RECONCILIATION'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying, 'CANCELLED'::character varying])::text[]))");
        });

        builder.Property(e => e.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("trips_created_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.HasKey(e => e.Id)
            .HasName("trips_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripCode)
            .HasColumnName("trip_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.CurrentDriverId)
            .HasColumnName("current_driver_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<TripStatus>())
            .HasSentinel((TripStatus)0)
            .HasDefaultValueSql("'WAITING_ASSIGNMENT'");

        builder.Property(e => e.PlannedStartAt)
            .HasColumnName("planned_start_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.PlannedEndAt)
            .HasColumnName("planned_end_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ActualStartAt)
            .HasColumnName("actual_start_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CompletedAt)
            .HasColumnName("completed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.PlannedDistanceKm)
            .HasColumnName("planned_distance_km")
            .HasPrecision(12, 3);

        builder.Property(e => e.ActualDistanceKm)
            .HasColumnName("actual_distance_km")
            .HasPrecision(12, 3);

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

        builder.HasIndex(e => e.RequestId, "trips_request_id_key")
            .HasDatabaseName("trips_request_id_key")
            .IsUnique();

        builder.HasIndex(e => e.TripCode, "trips_trip_code_key")
            .HasDatabaseName("trips_trip_code_key")
            .IsUnique();

        builder.HasIndex(e => new { e.CurrentDriverId, e.Status, e.PlannedStartAt }, "ix_trips_driver_status")
            .HasDatabaseName("ix_trips_driver_status");

        builder.HasOne(e => e.Request)
            .WithOne()
            .HasForeignKey<Trip>(e => e.RequestId)
            .HasConstraintName("trips_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.CurrentDriver)
            .WithMany()
            .HasForeignKey(e => e.CurrentDriverId)
            .HasConstraintName("trips_current_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(t => t.PlanningPolicyVersion).HasColumnName("planning_policy_version");
        builder.Property(t => t.DepotReturnDriverId).HasColumnName("depot_return_driver_id");
        builder.HasOne<Driver>()
            .WithMany()
            .HasForeignKey(t => t.DepotReturnDriverId)
            .OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("trips_depot_return_driver_id_fkey");
        builder.HasIndex(t => t.DepotReturnDriverId, "uq_driver_open_depot_return")
            .IsUnique()
            .HasFilter("depot_return_started_at IS NOT NULL AND depot_returned_at IS NULL");
        builder.Property(t => t.DepotReturnStartedAt).HasColumnName("depot_return_started_at");
        builder.Property(t => t.DepotReturnEstimatedAt).HasColumnName("depot_return_estimated_at");
        builder.Property(t => t.DepotReturnedAt).HasColumnName("depot_returned_at");
        builder.Property(t => t.DepotLatitude).HasColumnName("depot_latitude").HasPrecision(9, 6);
        builder.Property(t => t.DepotLongitude).HasColumnName("depot_longitude").HasPrecision(9, 6);
        builder.Property(t => t.DepotLocationSource).HasColumnName("depot_location_source");
        builder.Property(t => t.DepotReturnRouteSeconds).HasColumnName("depot_return_route_seconds");
        builder.Property(t => t.CustomerCompletedAt).HasColumnName("customer_completed_at").HasColumnType("timestamptz");
        builder.Property(t => t.WorkCompletedAt).HasColumnName("work_completed_at").HasColumnType("timestamptz");
        builder.Property(t => t.WorkEndLatitude).HasColumnName("work_end_latitude").HasPrecision(9, 6);
        builder.Property(t => t.WorkEndLongitude).HasColumnName("work_end_longitude").HasPrecision(9, 6);
        builder.Property(t => t.WorkEndAddress).HasColumnName("work_end_address");
        builder.Property(t => t.WorkEndSource).HasColumnName("work_end_source");
        builder.HasIndex(t => t.WorkCompletedAt, "ix_execution_work_completed")
            .HasFilter("work_completed_at IS NOT NULL");
    }
}
