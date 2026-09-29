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
            table.HasCheckConstraint("ck_return_handovers_status_1", "status IN ('PENDING','HANDED_OVER','CONFIRMED','DISPUTED')");
            table.HasCheckConstraint("ck_return_handover_time", "confirmed_at IS NULL OR handed_over_at IS NOT NULL AND confirmed_at >= handed_over_at");
        });

        builder.HasKey(e => e.Id)
            .HasName("return_handovers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("return_handover_id")
            .ValueGeneratedOnAdd();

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

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.TripId)
            .HasDatabaseName("ux_return_handovers_trip_id")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<ReturnHandover>(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
