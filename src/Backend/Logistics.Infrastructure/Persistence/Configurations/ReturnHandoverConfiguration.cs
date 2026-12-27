using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ReturnHandoverConfiguration : IEntityTypeConfiguration<ReturnHandover>
{
    public void Configure(EntityTypeBuilder<ReturnHandover> builder)
    {
        builder.ToTable("return_handovers", table =>
        {
            table.HasCheckConstraint("ck_return_handover_time", "((confirmed_at IS NULL) OR ((handed_over_at IS NOT NULL) AND (confirmed_at >= handed_over_at)))");
            table.HasCheckConstraint("return_handovers_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'HANDED_OVER'::character varying, 'CONFIRMED'::character varying, 'DISPUTED'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("return_handovers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("return_handover_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ReturnHandoverStatus>())
            .HasSentinel((ReturnHandoverStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.HandedOverAt)
            .HasColumnName("handed_over_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ConfirmedAt)
            .HasColumnName("confirmed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.Property(h => h.ArrivedAt)
            .HasColumnName("arrived_at")
            .HasColumnType("timestamptz");

        builder.Property(h => h.CompanyAddress)
            .HasColumnName("company_address");

        builder.Property(h => h.CompanyLatitude)
            .HasColumnName("company_latitude")
            .HasPrecision(9, 6);

        builder.Property(h => h.CompanyLongitude)
            .HasColumnName("company_longitude")
            .HasPrecision(9, 6);

        builder.Property(h => h.LocationSource)
            .HasColumnName("location_source");

        builder.HasIndex(h => h.TripId, "uq_execution_company_handover")
            .IsUnique()
            .HasFilter("company_address IS NOT NULL");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.TripId, "return_handovers_trip_id_key")
            .HasDatabaseName("return_handovers_trip_id_key")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<ReturnHandover>(e => e.TripId)
            .HasConstraintName("return_handovers_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("return_handovers_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
