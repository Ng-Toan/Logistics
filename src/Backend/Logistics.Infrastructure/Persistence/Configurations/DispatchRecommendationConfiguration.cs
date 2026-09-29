using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class DispatchRecommendationConfiguration : IEntityTypeConfiguration<DispatchRecommendation>
{
    public void Configure(EntityTypeBuilder<DispatchRecommendation> builder)
    {
        builder.ToTable("dispatch_recommendations", table =>
        {
            table.HasCheckConstraint("ck_dispatch_recommendations_rank_number_1", "rank_number > 0");
            table.HasCheckConstraint("ck_dispatch_recommendations_total_score_2", "total_score BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_dispatch_recommendations_schedule_score_3", "schedule_score BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_dispatch_recommendations_capacity_score_4", "capacity_score BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_dispatch_recommendations_distance_score_5", "distance_score BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_dispatch_recommendations_workload_score_6", "workload_score BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_dispatch_recommendations_explanation_7", "jsonb_typeof(explanation) = 'object'");
        });

        builder.HasKey(e => e.Id)
            .HasName("dispatch_recommendations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("dispatch_recommendation_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.RankNumber)
            .HasColumnName("rank_number");

        builder.Property(e => e.TotalScore)
            .HasColumnName("total_score")
            .HasPrecision(8, 4);

        builder.Property(e => e.ScheduleScore)
            .HasColumnName("schedule_score")
            .HasPrecision(8, 4);

        builder.Property(e => e.CapacityScore)
            .HasColumnName("capacity_score")
            .HasPrecision(8, 4);

        builder.Property(e => e.DistanceScore)
            .HasColumnName("distance_score")
            .HasPrecision(8, 4);

        builder.Property(e => e.WorkloadScore)
            .HasColumnName("workload_score")
            .HasPrecision(8, 4);

        builder.Property(e => e.Explanation)
            .HasColumnName("explanation")
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.ModelVersion)
            .HasColumnName("model_version")
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(e => e.GeneratedAt)
            .HasColumnName("generated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.SelectedByAdmin)
            .HasColumnName("selected_by_admin")
            .HasSentinel(false)
            .HasDefaultValueSql("false");

        builder.HasIndex(e => new { e.TripId, e.RankNumber })
            .HasDatabaseName("uq_dispatch_rank")
            .IsUnique();

        builder.HasIndex(e => new { e.TripId, e.DriverId })
            .HasDatabaseName("uq_dispatch_driver")
            .IsUnique();

        builder.HasIndex(e => e.TripId)
            .HasDatabaseName("ux_dispatch_selected")
            .IsUnique()
            .HasFilter("selected_by_admin");

        builder.HasOne(e => e.Trip)
            .WithOne()
            .HasForeignKey<DispatchRecommendation>(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
