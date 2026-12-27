using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TripStopConfiguration : IEntityTypeConfiguration<TripStop>
{
    public void Configure(EntityTypeBuilder<TripStop> builder)
    {
        builder.ToTable("trip_stops", table =>
        {
            table.HasCheckConstraint("ck_trip_stop_failure", "(((status)::text <> 'FAILED'::text) OR (COALESCE(length(btrim(failure_reason)), 0) > 0))");
            table.HasCheckConstraint("ck_execution_skipped", "NOT skipped_no_cargo OR (stop_type='DELIVERY' AND arrived_at IS NULL AND service_started_at IS NULL AND status='FAILED' AND completed_at IS NOT NULL)");
            table.HasCheckConstraint("trip_stops_actual_sequence_check", "((actual_sequence IS NULL) OR (actual_sequence > 0))");
            table.HasCheckConstraint("trip_stops_latitude_check", "((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))");
            table.HasCheckConstraint("trip_stops_longitude_check", "((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))");
            table.HasCheckConstraint("trip_stops_planned_sequence_check", "(planned_sequence > 0)");
            table.HasCheckConstraint("trip_stops_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ARRIVED'::character varying, 'IN_SERVICE'::character varying, 'COMPLETED'::character varying, 'PARTIAL'::character varying, 'FAILED'::character varying])::text[]))");
            table.HasCheckConstraint("trip_stops_stop_type_check", "((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_stops_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_stop_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.RequestStopId)
            .HasColumnName("request_stop_id");

        builder.Property(e => e.StopType)
            .HasColumnName("stop_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopType>());

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<TripStopStatus>())
            .HasSentinel((TripStopStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.PlannedSequence)
            .HasColumnName("planned_sequence");

        builder.Property(e => e.ActualSequence)
            .HasColumnName("actual_sequence");

        builder.Property(e => e.Address)
            .HasColumnName("address")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.Latitude)
            .HasColumnName("latitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.Longitude)
            .HasColumnName("longitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.Eta)
            .HasColumnName("eta")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ArrivedAt)
            .HasColumnName("arrived_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ServiceStartedAt)
            .HasColumnName("service_started_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CompletedAt)
            .HasColumnName("completed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.FailureReason)
            .HasColumnName("failure_reason")
            .HasColumnType("text");

        builder.Property(s => s.SkippedNoCargo)
            .HasColumnName("skipped_no_cargo")
            .HasDefaultValueSql("false");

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

        builder.HasIndex(e => e.RequestStopId, "trip_stops_request_stop_id_key")
            .HasDatabaseName("trip_stops_request_stop_id_key")
            .IsUnique();

        builder.HasIndex(e => new { e.TripId, e.PlannedSequence }, "uq_trip_stop_sequence")
            .HasDatabaseName("uq_trip_stop_sequence")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("trip_stops_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.RequestStop)
            .WithOne()
            .HasForeignKey<TripStop>(e => e.RequestStopId)
            .HasConstraintName("trip_stops_request_stop_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
