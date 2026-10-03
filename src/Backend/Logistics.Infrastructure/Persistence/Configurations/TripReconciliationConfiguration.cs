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
            table.HasCheckConstraint("ck_reconciliation_approval", "((((status)::text = 'APPROVED'::text) AND (approved_at IS NOT NULL) AND (approved_distance_km IS NOT NULL)) OR ((status)::text <> 'APPROVED'::text))");
            table.HasCheckConstraint("trip_reconciliations_approved_distance_km_check", "((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric))");
            table.HasCheckConstraint("trip_reconciliations_failed_stop_count_check", "(failed_stop_count >= 0)");
            table.HasCheckConstraint("trip_reconciliations_returned_cargo_count_check", "(returned_cargo_count >= 0)");
            table.HasCheckConstraint("trip_reconciliations_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'IN_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying])::text[]))");
            table.HasCheckConstraint("trip_reconciliations_successful_stop_count_check", "(successful_stop_count >= 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_reconciliations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_reconciliation_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => e.TripId, "trip_reconciliations_trip_id_key")
            .HasDatabaseName("trip_reconciliations_trip_id_key")
            .IsUnique();

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<TripReconciliation>(e => e.TripId)
            .HasConstraintName("trip_reconciliations_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
