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
            table.HasCheckConstraint("ck_trip_stops_stop_type_1", "stop_type IN ('PICKUP','DELIVERY')");
            table.HasCheckConstraint("ck_trip_stops_status_2", "status IN ('PENDING','ARRIVED','IN_SERVICE','COMPLETED','PARTIAL','FAILED')");
            table.HasCheckConstraint("ck_trip_stops_planned_sequence_3", "planned_sequence > 0");
            table.HasCheckConstraint("ck_trip_stops_actual_sequence_4", "actual_sequence IS NULL OR actual_sequence > 0");
            table.HasCheckConstraint("ck_trip_stops_latitude_5", "latitude BETWEEN -90 AND 90");
            table.HasCheckConstraint("ck_trip_stops_longitude_6", "longitude BETWEEN -180 AND 180");
            table.HasCheckConstraint("ck_trip_stop_failure", "status <> 'FAILED' OR length(trim(failure_reason)) > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_stops_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_stop_id")
            .ValueGeneratedOnAdd();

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

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.RequestStopId)
            .HasDatabaseName("ux_trip_stops_request_stop_id")
            .IsUnique();

        builder.HasIndex(e => new { e.TripId, e.PlannedSequence })
            .HasDatabaseName("uq_trip_stop_sequence")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.RequestStop)
            .WithOne()
            .HasForeignKey<TripStop>(e => e.RequestStopId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
