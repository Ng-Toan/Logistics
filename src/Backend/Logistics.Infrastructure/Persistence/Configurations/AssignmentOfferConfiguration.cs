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
            table.HasCheckConstraint("assignment_offers_schedule_snapshot_check", "(jsonb_typeof(schedule_snapshot) = 'object'::text)");
            table.HasCheckConstraint("assignment_offers_status_check", "((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'EXPIRED'::character varying, 'REVOKED'::character varying])::text[]))");
            table.HasCheckConstraint("ck_offer_expiry", "(expires_at > offered_at)");
            table.HasCheckConstraint("ck_offer_response", "((((status)::text = 'PENDING'::text) AND (responded_at IS NULL)) OR (((status)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying])::text[])) AND (responded_at IS NOT NULL)) OR ((status)::text = ANY ((ARRAY['EXPIRED'::character varying, 'REVOKED'::character varying])::text[])))");
        });

        builder.HasKey(e => e.Id)
            .HasName("assignment_offers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("assignment_offer_id")
            .UseIdentityAlwaysColumn();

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
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => e.DriverId, "ux_offer_one_pending_driver")
            .HasDatabaseName("ux_offer_one_pending_driver")
            .IsUnique()
            .HasFilter("((status)::text = 'PENDING'::text)");

        builder.HasIndex(e => e.TripId, "ux_offer_one_pending_trip")
            .HasDatabaseName("ux_offer_one_pending_trip")
            .IsUnique()
            .HasFilter("((status)::text = 'PENDING'::text)");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("assignment_offers_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("assignment_offers_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
