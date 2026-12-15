using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class RequestStopConfiguration : IEntityTypeConfiguration<RequestStop>
{
    public void Configure(EntityTypeBuilder<RequestStop> builder)
    {
        builder.Property(e => e.HandlingProvider).HasColumnName("handling_provider").HasMaxLength(20);
        builder.Property(e => e.LocationConfirmedAt)
            .HasColumnName("location_confirmed_at").HasColumnType("timestamptz");
        builder.ToTable("request_stops", table =>
        {
            table.HasCheckConstraint("ck_request_stop_window", "(((window_start_at IS NULL) AND (window_end_at IS NULL)) OR ((window_start_at IS NOT NULL) AND (window_end_at > window_start_at)))");
            table.HasCheckConstraint("request_stops_address_check", "(length(TRIM(BOTH FROM address)) >= 5)");
            table.HasCheckConstraint("request_stops_contact_phone_check", "((contact_phone)::text ~ '^\\+?[0-9]{9,15}$'::text)");
            table.HasCheckConstraint("request_stops_latitude_check", "((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))");
            table.HasCheckConstraint("request_stops_longitude_check", "((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))");
            table.HasCheckConstraint("request_stops_sequence_number_check", "(sequence_number > 0)");
            table.HasCheckConstraint("request_stops_stop_type_check", "((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("request_stops_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("request_stop_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.SupplierId)
            .HasColumnName("supplier_id");

        builder.Property(e => e.StopType)
            .HasColumnName("stop_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopType>());

        builder.Property(e => e.SequenceNumber)
            .HasColumnName("sequence_number");

        builder.Property(e => e.ContactName)
            .HasColumnName("contact_name")
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(e => e.ContactPhone)
            .HasColumnName("contact_phone")
            .HasMaxLength(20)
            .IsRequired();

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

        builder.Property(e => e.WindowStartAt)
            .HasColumnName("window_start_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.WindowEndAt)
            .HasColumnName("window_end_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.RequestId, e.SequenceNumber }, "uq_request_stop_sequence")
            .HasDatabaseName("uq_request_stop_sequence")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.StopType, e.SequenceNumber }, "ix_request_stops_request_type")
            .HasDatabaseName("ix_request_stops_request_type");

        builder.HasOne(e => e.Request)
            .WithMany(e => e.Stops)
            .HasForeignKey(e => e.RequestId)
            .HasConstraintName("request_stops_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Supplier)
            .WithMany(e => e.RequestStops)
            .HasForeignKey(e => e.SupplierId)
            .HasConstraintName("request_stops_supplier_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
