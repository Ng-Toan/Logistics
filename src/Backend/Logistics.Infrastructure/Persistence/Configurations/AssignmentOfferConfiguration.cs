using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class AssignmentOfferConfiguration : IEntityTypeConfiguration<AssignmentOffer>
{
    public void Configure(EntityTypeBuilder<AssignmentOffer> builder)
    {
        builder.ToTable("assignment_offers", table =>
        {
            table.HasCheckConstraint("ck_assignment_offers_status_1", "status IN ('PENDING','ACCEPTED','REJECTED','EXPIRED','REVOKED')");
            table.HasCheckConstraint("ck_assignment_offers_schedule_snapshot_2", "jsonb_typeof(schedule_snapshot) = 'object'");
            table.HasCheckConstraint("ck_offer_expiry", "expires_at > offered_at");
            table.HasCheckConstraint("ck_offer_response", "(status = 'PENDING' AND responded_at IS NULL) OR (status IN ('ACCEPTED','REJECTED') AND responded_at IS NOT NULL) OR status IN ('EXPIRED','REVOKED')");
        });

        builder.HasKey(e => e.Id)
            .HasName("assignment_offers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("assignment_offer_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<AssignmentOfferStatus>())
            .HasSentinel((AssignmentOfferStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.OfferedAt)
            .HasColumnName("offered_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RespondedAt)
            .HasColumnName("responded_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RejectionReason)
            .HasColumnName("rejection_reason")
            .HasColumnType("text");

        builder.Property(e => e.ScheduleSnapshot)
            .HasColumnName("schedule_snapshot")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.HasIndex(e => e.TripId)
            .HasDatabaseName("ux_offer_one_pending_trip")
            .IsUnique()
            .HasFilter("status = 'PENDING'");

        builder.HasIndex(e => e.DriverId)
            .HasDatabaseName("ux_offer_one_pending_driver")
            .IsUnique()
            .HasFilter("status = 'PENDING'");

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<AssignmentOffer>(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithOne()
            .HasForeignKey<AssignmentOffer>(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
