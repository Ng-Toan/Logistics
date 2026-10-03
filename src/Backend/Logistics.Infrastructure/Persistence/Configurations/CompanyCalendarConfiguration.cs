using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CompanyCalendarConfiguration : IEntityTypeConfiguration<CompanyCalendar>
{
    public void Configure(EntityTypeBuilder<CompanyCalendar> builder)
    {
        builder.ToTable("company_calendar", table =>
        {
            table.HasCheckConstraint("ck_calendar_time", "(((NOT is_working_day) AND (start_time IS NULL) AND (end_time IS NULL)) OR (is_working_day AND (start_time IS NOT NULL) AND (end_time > start_time)))");
            table.HasCheckConstraint("ck_calendar_type", "((((day_type)::text = 'HOLIDAY'::text) AND (NOT is_working_day)) OR (((day_type)::text = 'SPECIAL_WORKDAY'::text) AND is_working_day))");
            table.HasCheckConstraint("company_calendar_day_name_check", "(length(TRIM(BOTH FROM day_name)) > 0)");
            table.HasCheckConstraint("company_calendar_day_type_check", "((day_type)::text = ANY ((ARRAY['HOLIDAY'::character varying, 'SPECIAL_WORKDAY'::character varying])::text[]))");
        });

        builder.HasKey(e => e.CalendarDate)
            .HasName("company_calendar_pkey");

        builder.Property(e => e.CalendarDate)
            .HasColumnName("calendar_date")
            .HasColumnType("date");

        builder.Property(e => e.DayType)
            .HasColumnName("day_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<CompanyCalendarDayType>());

        builder.Property(e => e.DayName)
            .HasColumnName("day_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.IsWorkingDay)
            .HasColumnName("is_working_day");

        builder.Property(e => e.StartTime)
            .HasColumnName("start_time")
            .HasColumnType("time");

        builder.Property(e => e.EndTime)
            .HasColumnName("end_time")
            .HasColumnType("time");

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
    }
}
