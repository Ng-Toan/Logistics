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
            table.HasCheckConstraint("ck_schedule_entry_shift", "((((entry_type)::text = 'SHIFT'::text) AND ((shift_type)::text = ANY ((ARRAY['MORNING'::character varying, 'AFTERNOON'::character varying, 'NIGHT'::character varying])::text[]))) OR (((entry_type)::text = ANY ((ARRAY['LEAVE'::character varying, 'DAY_OFF'::character varying])::text[])) AND (shift_type IS NULL)))");
            table.HasCheckConstraint("work_schedule_entries_check", "(end_at > start_at)");
            table.HasCheckConstraint("work_schedule_entries_entry_type_check", "((entry_type)::text = ANY ((ARRAY['SHIFT'::character varying, 'LEAVE'::character varying, 'DAY_OFF'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("work_schedule_entries_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("work_schedule_entry_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => new { e.WorkScheduleId, e.DriverId, e.StartAt, e.EndAt }, "uq_schedule_entry")
            .HasDatabaseName("uq_schedule_entry")
            .IsUnique();

        builder.HasIndex(e => new { e.DriverId, e.StartAt, e.EndAt }, "ix_schedule_entries_driver")
            .HasDatabaseName("ix_schedule_entries_driver");

        builder.HasOne(e => e.WorkSchedule)
            .WithMany()
            .HasForeignKey(e => e.WorkScheduleId)
            .HasConstraintName("work_schedule_entries_work_schedule_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Driver)
            .WithMany()
            .HasForeignKey(e => e.DriverId)
            .HasConstraintName("work_schedule_entries_driver_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
