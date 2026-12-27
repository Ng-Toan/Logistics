using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class GpsRealtimeOutboxConfiguration : IEntityTypeConfiguration<GpsRealtimeOutbox>
{
    public void Configure(EntityTypeBuilder<GpsRealtimeOutbox> builder)
    {
        builder.ToTable("gps_realtime_outbox");
        builder.HasKey(x => x.GpsLocationId);
        builder.Property(x => x.GpsLocationId).HasColumnName("gps_location_id").ValueGeneratedNever();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        builder.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("timestamptz");
        builder.Property(x => x.AttemptCount).HasColumnName("attempt_count");
        builder.Property(x => x.PublishedAt).HasColumnName("published_at").HasColumnType("timestamptz");
        builder.HasOne(x => x.GpsLocation).WithOne().HasForeignKey<GpsRealtimeOutbox>(x => x.GpsLocationId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.NextAttemptAt, x.GpsLocationId }, "ix_gps_realtime_outbox_pending")
            .HasFilter("published_at IS NULL");
        builder.HasIndex(o => o.PublishedAt, "ix_execution_outbox_published")
            .HasFilter("published_at IS NOT NULL");
    }
}
