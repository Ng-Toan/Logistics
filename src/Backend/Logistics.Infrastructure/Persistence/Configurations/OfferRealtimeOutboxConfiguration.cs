using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class OfferRealtimeOutboxConfiguration : IEntityTypeConfiguration<OfferRealtimeOutbox>
{
    public void Configure(EntityTypeBuilder<OfferRealtimeOutbox> builder)
    {
        builder.ToTable("offer_realtime_outbox");
        builder.HasKey(x => new { x.AssignmentOfferId, x.EventKind });
        builder.Property(x => x.AssignmentOfferId).HasColumnName("assignment_offer_id").ValueGeneratedNever();
        builder.Property(x => x.EventKind).HasColumnName("event_kind").HasMaxLength(32);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        builder.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("timestamptz");
        builder.Property(x => x.AttemptCount).HasColumnName("attempt_count");
        builder.Property(x => x.PublishedAt).HasColumnName("published_at").HasColumnType("timestamptz");
        builder.HasOne(x => x.AssignmentOffer).WithMany().HasForeignKey(x => x.AssignmentOfferId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.NextAttemptAt, x.AssignmentOfferId }, "ix_offer_realtime_outbox_pending")
            .HasFilter("published_at IS NULL");
    }
}
