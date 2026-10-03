using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TripExpenseConfiguration : IEntityTypeConfiguration<TripExpense>
{
    public void Configure(EntityTypeBuilder<TripExpense> builder)
    {
        builder.ToTable("trip_expenses", table =>
        {
            table.HasCheckConstraint("trip_expenses_amount_check", "(amount > (0)::numeric)");
            table.HasCheckConstraint("trip_expenses_description_check", "(length(TRIM(BOTH FROM description)) > 0)");
            table.HasCheckConstraint("trip_expenses_expense_type_check", "((expense_type)::text = ANY ((ARRAY['FUEL'::character varying, 'TOLL'::character varying, 'PARKING'::character varying, 'REPAIR'::character varying, 'OTHER'::character varying])::text[]))");
            table.HasCheckConstraint("trip_expenses_row_version_check", "(row_version >= 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_expenses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_expense_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.ExpenseType)
            .HasColumnName("expense_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<TripExpenseType>());

        builder.Property(e => e.Amount)
            .HasColumnName("amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.Description)
            .HasColumnName("description")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.IncurredAt)
            .HasColumnName("incurred_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP")
            .ValueGeneratedOnAddOrUpdate();

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => new { e.TripId, e.IncurredAt }, "ix_expenses_trip")
            .HasDatabaseName("ix_expenses_trip");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("trip_expenses_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
