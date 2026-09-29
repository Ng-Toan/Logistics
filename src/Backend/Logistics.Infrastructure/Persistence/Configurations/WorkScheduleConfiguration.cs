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
            table.HasCheckConstraint("ck_work_schedules_period_end_1", "period_end >= period_start");
            table.HasCheckConstraint("ck_work_schedules_status_2", "status IN ('DRAFT','PUBLISHED','ARCHIVED')");
            table.HasCheckConstraint("ck_schedule_published", "(status = 'DRAFT' AND published_at IS NULL) OR (status IN ('PUBLISHED','ARCHIVED') AND published_at IS NOT NULL)");
        });

        builder.HasKey(e => e.Id)
            .HasName("work_schedules_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("work_schedule_id")
            .ValueGeneratedOnAdd();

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
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");
    }
}
