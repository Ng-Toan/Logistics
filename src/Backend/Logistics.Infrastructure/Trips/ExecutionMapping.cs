using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Trips;

internal sealed class ExecutionGpsMapping : IEntityTypeConfiguration<GpsLocation>
{
    public void Configure(EntityTypeBuilder<GpsLocation> b)
    {
        b.Property(g => g.SampleId).HasColumnName("sample_id");
        b.HasIndex(g => new { g.TripId, g.SampleId }, "uq_execution_gps_sample").IsUnique().HasFilter("sample_id IS NOT NULL");
        b.HasIndex(g => new { g.TripId, g.ReceivedAt }, "ix_execution_gps_received").IsDescending(false,true);
    }
}

internal sealed class ExecutionTripMapping : IEntityTypeConfiguration<Trip>
{
    public void Configure(EntityTypeBuilder<Trip> b)
    {
        b.Property(t => t.PlanningPolicyVersion).HasColumnName("planning_policy_version");
        b.Property(t => t.DepotReturnDriverId).HasColumnName("depot_return_driver_id");
        b.HasOne<Driver>().WithMany().HasForeignKey(t => t.DepotReturnDriverId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("trips_depot_return_driver_id_fkey");
        b.HasIndex(t=>t.DepotReturnDriverId,"uq_driver_open_depot_return").IsUnique().HasFilter("depot_return_started_at IS NOT NULL AND depot_returned_at IS NULL");
        b.ToTable("trips", t => t.HasCheckConstraint("ck_trip_depot_return", "(depot_return_started_at IS NULL AND depot_return_driver_id IS NULL AND depot_return_estimated_at IS NULL AND depot_returned_at IS NULL AND depot_latitude IS NULL AND depot_longitude IS NULL AND depot_location_source IS NULL AND depot_return_route_seconds IS NULL) OR (depot_return_started_at IS NOT NULL AND depot_return_driver_id IS NOT NULL AND work_completed_at IS NOT NULL AND depot_return_started_at>=work_completed_at AND depot_return_estimated_at IS NOT NULL AND depot_return_route_seconds IS NOT NULL AND depot_return_route_seconds>=0 AND depot_return_route_seconds<'Infinity'::double precision AND depot_return_estimated_at=depot_return_started_at+make_interval(secs=>depot_return_route_seconds) AND (depot_returned_at IS NULL OR depot_returned_at>=depot_return_started_at) AND depot_latitude IS NOT NULL AND depot_latitude BETWEEN -90 AND 90 AND depot_longitude IS NOT NULL AND depot_longitude BETWEEN -180 AND 180 AND NOT(depot_latitude=0 AND depot_longitude=0) AND depot_location_source IS NOT NULL AND length(btrim(depot_location_source))>0)"));
        b.Property(t => t.DepotReturnStartedAt).HasColumnName("depot_return_started_at");
        b.Property(t => t.DepotReturnEstimatedAt).HasColumnName("depot_return_estimated_at");
        b.Property(t => t.DepotReturnedAt).HasColumnName("depot_returned_at");
        b.Property(t => t.DepotLatitude).HasColumnName("depot_latitude").HasPrecision(9,6);
        b.Property(t => t.DepotLongitude).HasColumnName("depot_longitude").HasPrecision(9,6);
        b.Property(t => t.DepotLocationSource).HasColumnName("depot_location_source");
        b.Property(t => t.DepotReturnRouteSeconds).HasColumnName("depot_return_route_seconds");
        b.Property(t => t.CustomerCompletedAt).HasColumnName("customer_completed_at").HasColumnType("timestamptz");
        b.Property(t => t.WorkCompletedAt).HasColumnName("work_completed_at").HasColumnType("timestamptz");
        b.Property(t => t.WorkEndLatitude).HasColumnName("work_end_latitude").HasPrecision(9,6);
        b.Property(t => t.WorkEndLongitude).HasColumnName("work_end_longitude").HasPrecision(9,6);
        b.Property(t => t.WorkEndAddress).HasColumnName("work_end_address");
        b.Property(t => t.WorkEndSource).HasColumnName("work_end_source");
        b.HasIndex(t => t.WorkCompletedAt, "ix_execution_work_completed").HasFilter("work_completed_at IS NOT NULL");
        b.ToTable("trips", t => t.HasCheckConstraint("ck_execution_work_time", "work_completed_at IS NULL OR (actual_start_at IS NOT NULL AND customer_completed_at IS NOT NULL AND work_completed_at>=customer_completed_at AND customer_completed_at>=actual_start_at)"));
    }
}
internal sealed class ExecutionAssignmentMapping : IEntityTypeConfiguration<TripAssignment>
{
    public void Configure(EntityTypeBuilder<TripAssignment> b)
    {
        b.Property(a => a.ConnectionSourceTripId).HasColumnName("connection_source_trip_id");
        b.Property(a => a.ConnectionMode).HasColumnName("connection_mode");
        b.Property(a => a.ChainBasis).HasColumnName("chain_basis");
        b.HasOne<Trip>().WithMany().HasForeignKey(a => a.ConnectionSourceTripId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("trip_assignments_connection_source_trip_id_fkey");
        b.HasIndex(a=>a.ConnectionSourceTripId,"ix_assignment_connection_source");
        b.ToTable("trip_assignments", t=>t.HasCheckConstraint("ck_assignment_connection", "(connection_source_trip_id IS NULL AND connection_mode IS NULL) OR (connection_source_trip_id IS NOT NULL AND connection_source_trip_id<>trip_id AND connection_mode IS NOT NULL AND connection_mode IN ('Direct','ViaDepot','FromDepot'))"));
    }
}
internal sealed class ExecutionStopMapping : IEntityTypeConfiguration<TripStop>
{
    public void Configure(EntityTypeBuilder<TripStop> b)
    {
        b.Property(s => s.SkippedNoCargo).HasColumnName("skipped_no_cargo").HasDefaultValueSql("false");
        b.ToTable("trip_stops", t => t.HasCheckConstraint("ck_execution_skipped", "NOT skipped_no_cargo OR (stop_type='DELIVERY' AND arrived_at IS NULL AND service_started_at IS NULL AND status='FAILED' AND completed_at IS NOT NULL)"));
    }
}
internal sealed class ExecutionHandoverMapping : IEntityTypeConfiguration<ReturnHandover>
{
    public void Configure(EntityTypeBuilder<ReturnHandover> b)
    {
        b.Property(h => h.ArrivedAt).HasColumnName("arrived_at").HasColumnType("timestamptz");
        b.Property(h => h.CompanyAddress).HasColumnName("company_address");
        b.Property(h => h.CompanyLatitude).HasColumnName("company_latitude").HasPrecision(9,6);
        b.Property(h => h.CompanyLongitude).HasColumnName("company_longitude").HasPrecision(9,6);
        b.Property(h => h.LocationSource).HasColumnName("location_source");
        b.HasIndex(h => h.TripId, "uq_execution_company_handover").IsUnique().HasFilter("company_address IS NOT NULL");
    }
}
internal sealed class ExecutionOutboxMapping : IEntityTypeConfiguration<GpsRealtimeOutbox>
{
    public void Configure(EntityTypeBuilder<GpsRealtimeOutbox> b) => b.HasIndex(o => o.PublishedAt, "ix_execution_outbox_published").HasFilter("published_at IS NOT NULL");
}
