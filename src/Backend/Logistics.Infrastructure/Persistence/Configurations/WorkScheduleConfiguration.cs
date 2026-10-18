using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class WorkScheduleConfiguration : IEntityTypeConfiguration<WorkSchedule>
{
    public void Configure(EntityTypeBuilder<WorkSchedule> builder)
    {
        builder.ToTable("work_schedules", table =>
        {
            table.HasCheckConstraint("ck_schedule_published", "((((status)::text = 'DRAFT'::text) AND (published_at IS NULL)) OR (((status)::text = 'PUBLISHED'::text) AND (published_at IS NOT NULL)))");
            table.HasCheckConstraint("work_schedules_check", "(period_end >= period_start)");
            table.HasCheckConstraint("ck_work_schedules_full_week", "(extract(isodow FROM period_start) = 1) AND (period_end = (period_start + 6))");
            table.HasCheckConstraint("work_schedules_status_check", "((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PUBLISHED'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("work_schedules_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("work_schedule_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.ScheduleCode)
            .HasColumnName("schedule_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.PeriodStart)
            .HasColumnName("period_start")
            .HasColumnType("date");

        builder.Property(e => e.PeriodEnd)
            .HasColumnName("period_end")
            .HasColumnType("date");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<WorkScheduleStatus>())
            .HasSentinel((WorkScheduleStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.PublishedAt)
            .HasColumnName("published_at")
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
        // Indexes on lower(...) are created by logistics_schema_reference.sql.
        builder.HasIndex(e => e.PeriodStart, "ux_work_schedules_week").IsUnique();
    }
}
