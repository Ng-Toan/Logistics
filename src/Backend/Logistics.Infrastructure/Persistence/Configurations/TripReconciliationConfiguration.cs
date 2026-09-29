using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TripReconciliationConfiguration : IEntityTypeConfiguration<TripReconciliation>
{
    public void Configure(EntityTypeBuilder<TripReconciliation> builder)
    {
        builder.ToTable("trip_reconciliations", table =>
        {
            table.HasCheckConstraint("ck_trip_reconciliations_status_1", "status IN ('PENDING','IN_REVIEW','APPROVED','REJECTED')");
            table.HasCheckConstraint("ck_trip_reconciliations_successful_stop_count_2", "successful_stop_count >= 0");
            table.HasCheckConstraint("ck_trip_reconciliations_failed_stop_count_3", "failed_stop_count >= 0");
            table.HasCheckConstraint("ck_trip_reconciliations_returned_cargo_count_4", "returned_cargo_count >= 0");
            table.HasCheckConstraint("ck_trip_reconciliations_approved_distance_km_5", "approved_distance_km IS NULL OR approved_distance_km >= 0");
            table.HasCheckConstraint("ck_reconciliation_approval", "(status = 'APPROVED' AND approved_at IS NOT NULL AND approved_distance_km IS NOT NULL) OR status <> 'APPROVED'");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_reconciliations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_reconciliation_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<TripReconciliationStatus>())
            .HasSentinel((TripReconciliationStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.SuccessfulStopCount)
            .HasColumnName("successful_stop_count")
            .HasDefaultValueSql("0");

        builder.Property(e => e.FailedStopCount)
            .HasColumnName("failed_stop_count")
            .HasDefaultValueSql("0");

        builder.Property(e => e.ReturnedCargoCount)
            .HasColumnName("returned_cargo_count")
            .HasDefaultValueSql("0");

        builder.Property(e => e.ApprovedDistanceKm)
            .HasColumnName("approved_distance_km")
            .HasPrecision(12, 3);

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.Property(e => e.ApprovedAt)
            .HasColumnName("approved_at")
            .HasColumnType("timestamptz");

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

        builder.HasIndex(e => e.TripId)
            .HasDatabaseName("ux_trip_reconciliations_trip_id")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<TripReconciliation>(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
