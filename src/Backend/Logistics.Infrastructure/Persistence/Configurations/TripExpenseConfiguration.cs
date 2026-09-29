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
            table.HasCheckConstraint("ck_trip_expenses_expense_type_1", "expense_type IN ('FUEL','TOLL','PARKING','REPAIR','OTHER')");
            table.HasCheckConstraint("ck_trip_expenses_amount_2", "amount > 0");
            table.HasCheckConstraint("ck_trip_expenses_description_3", "length(trim(description)) > 0");
            table.HasCheckConstraint("ck_trip_expenses_row_version_4", "row_version >= 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("trip_expenses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("trip_expense_id")
            .ValueGeneratedOnAdd();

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
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.HasIndex(e => new { e.TripId, e.IncurredAt })
            .HasDatabaseName("ix_expenses_trip");

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
