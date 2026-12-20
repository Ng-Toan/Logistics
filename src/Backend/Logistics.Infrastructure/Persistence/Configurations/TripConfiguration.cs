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
    }
}
