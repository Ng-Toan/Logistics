using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class GpsLocationConfiguration : IEntityTypeConfiguration<GpsLocation>
{
    public void Configure(EntityTypeBuilder<GpsLocation> builder)
    {
        builder.ToTable("gps_locations", table =>
        {
            table.HasCheckConstraint("ck_gps_receive", "(received_at >= recorded_at)");
            table.HasCheckConstraint("gps_locations_accuracy_meters_check", "((accuracy_meters IS NULL) OR (accuracy_meters >= (0)::numeric))");
            table.HasCheckConstraint("gps_locations_heading_degrees_check", "((heading_degrees IS NULL) OR ((heading_degrees >= (0)::numeric) AND (heading_degrees <= (360)::numeric)))");
            table.HasCheckConstraint("gps_locations_latitude_check", "((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))");
            table.HasCheckConstraint("gps_locations_longitude_check", "((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))");
            table.HasCheckConstraint("gps_locations_source_check", "((source)::text = ANY ((ARRAY['REAL'::character varying, 'SIMULATED'::character varying])::text[]))");
            table.HasCheckConstraint("gps_locations_speed_kph_check", "((speed_kph IS NULL) OR (speed_kph >= (0)::numeric))");
        });

        builder.HasKey(e => e.Id)
            .HasName("gps_locations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("gps_location_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.Latitude)
            .HasColumnName("latitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.Longitude)
            .HasColumnName("longitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.AccuracyMeters)
            .HasColumnName("accuracy_meters")
            .HasPrecision(10, 2);

        builder.Property(e => e.SpeedKph)
            .HasColumnName("speed_kph")
            .HasPrecision(10, 2);

        builder.Property(e => e.HeadingDegrees)
            .HasColumnName("heading_degrees")
            .HasPrecision(6, 2);

        builder.Property(e => e.Source)
            .HasColumnName("source")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<GpsSource>());

        builder.Property(e => e.RecordedAt)
            .HasColumnName("recorded_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ReceivedAt)
            .HasColumnName("received_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.SampleId)
            .HasColumnName("sample_id");

        builder.HasIndex(e => new { e.DriverId, e.RecordedAt }, "ix_gps_driver_time")
            .HasDatabaseName("ix_gps_driver_time")
            .IsDescending(false, true);

        builder.HasIndex(e => new { e.TripId, e.RecordedAt }, "ix_gps_trip_time")
            .HasDatabaseName("ix_gps_trip_time")
            .IsDescending(false, true);

        builder.HasIndex(e => new { e.TripId, e.SampleId }, "uq_execution_gps_sample")
            .IsUnique()
            .HasFilter("sample_id IS NOT NULL");

        builder.HasIndex(e => new { e.TripId, e.ReceivedAt }, "ix_execution_gps_received")
            .IsDescending(false, true);

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("gps_locations_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("gps_locations_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
