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
            table.HasCheckConstraint("ck_gps_locations_latitude_1", "latitude BETWEEN -90 AND 90");
            table.HasCheckConstraint("ck_gps_locations_longitude_2", "longitude BETWEEN -180 AND 180");
            table.HasCheckConstraint("ck_gps_locations_accuracy_meters_3", "accuracy_meters IS NULL OR accuracy_meters >= 0");
            table.HasCheckConstraint("ck_gps_locations_speed_kph_4", "speed_kph IS NULL OR speed_kph >= 0");
            table.HasCheckConstraint("ck_gps_locations_heading_degrees_5", "heading_degrees IS NULL OR heading_degrees BETWEEN 0 AND 360");
            table.HasCheckConstraint("ck_gps_locations_source_6", "source IN ('REAL','SIMULATED')");
            table.HasCheckConstraint("ck_gps_receive", "received_at >= recorded_at");
        });

        builder.HasKey(e => e.Id)
            .HasName("gps_locations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("gps_location_id")
            .ValueGeneratedOnAdd();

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

        builder.HasIndex(e => new { e.TripId, e.RecordedAt })
            .HasDatabaseName("ix_gps_trip_time")
            .IsDescending(false, true);

        builder.HasIndex(e => new { e.DriverId, e.RecordedAt })
            .HasDatabaseName("ix_gps_driver_time")
            .IsDescending(false, true);

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
