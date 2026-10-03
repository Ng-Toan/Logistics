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
            table.HasCheckConstraint("dispatch_recommendations_capacity_score_check", "((capacity_score >= (0)::numeric) AND (capacity_score <= (100)::numeric))");
            table.HasCheckConstraint("dispatch_recommendations_distance_score_check", "((distance_score >= (0)::numeric) AND (distance_score <= (100)::numeric))");
            table.HasCheckConstraint("dispatch_recommendations_explanation_check", "(jsonb_typeof(explanation) = 'object'::text)");
            table.HasCheckConstraint("dispatch_recommendations_rank_number_check", "(rank_number > 0)");
            table.HasCheckConstraint("dispatch_recommendations_schedule_score_check", "((schedule_score >= (0)::numeric) AND (schedule_score <= (100)::numeric))");
            table.HasCheckConstraint("dispatch_recommendations_total_score_check", "((total_score >= (0)::numeric) AND (total_score <= (100)::numeric))");
            table.HasCheckConstraint("dispatch_recommendations_workload_score_check", "((workload_score >= (0)::numeric) AND (workload_score <= (100)::numeric))");
        });

        builder.HasKey(e => e.Id)
            .HasName("dispatch_recommendations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("dispatch_recommendation_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => new { e.TripId, e.DriverId }, "uq_dispatch_driver")
            .HasDatabaseName("uq_dispatch_driver")
            .IsUnique();

        builder.HasIndex(e => new { e.TripId, e.RankNumber }, "uq_dispatch_rank")
            .HasDatabaseName("uq_dispatch_rank")
            .IsUnique();

        builder.HasIndex(e => e.TripId, "ux_dispatch_selected")
            .HasDatabaseName("ux_dispatch_selected")
            .IsUnique()
            .HasFilter("selected_by_admin");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("dispatch_recommendations_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("dispatch_recommendations_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
