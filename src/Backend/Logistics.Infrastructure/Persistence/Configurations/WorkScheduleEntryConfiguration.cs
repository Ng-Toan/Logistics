using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class WorkScheduleEntryConfiguration : IEntityTypeConfiguration<WorkScheduleEntry>
{
    public void Configure(EntityTypeBuilder<WorkScheduleEntry> builder)
    {
        builder.ToTable("work_schedule_entries", table =>
        {
            table.HasCheckConstraint("ck_work_schedule_entries_entry_type_1", "entry_type IN ('SHIFT','LEAVE','DAY_OFF')");
            table.HasCheckConstraint("ck_work_schedule_entries_end_at_2", "end_at > start_at");
            table.HasCheckConstraint("ck_schedule_entry_shift", "(entry_type = 'SHIFT' AND shift_type IN ('MORNING','AFTERNOON','NIGHT')) OR (entry_type IN ('LEAVE','DAY_OFF') AND shift_type IS NULL)");
        });

        builder.HasKey(e => e.Id)
            .HasName("work_schedule_entries_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("work_schedule_entry_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.WorkScheduleId)
            .HasColumnName("work_schedule_id");

        builder.Property(e => e.DriverId)
            .HasColumnName("driver_id");

        builder.Property(e => e.EntryType)
            .HasColumnName("entry_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ScheduleEntryType>());

        builder.Property(e => e.ShiftType)
            .HasColumnName("shift_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ShiftType>());

        builder.Property(e => e.StartAt)
            .HasColumnName("start_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.EndAt)
            .HasColumnName("end_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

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

        builder.HasIndex(e => new { e.WorkScheduleId, e.DriverId, e.StartAt, e.EndAt })
            .HasDatabaseName("uq_schedule_entry")
            .IsUnique();

        builder.HasIndex(e => new { e.DriverId, e.StartAt, e.EndAt })
            .HasDatabaseName("ix_schedule_entries_driver");

        builder.HasOne(e => e.WorkSchedule)
            .WithMany()
            .HasForeignKey(e => e.WorkScheduleId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
