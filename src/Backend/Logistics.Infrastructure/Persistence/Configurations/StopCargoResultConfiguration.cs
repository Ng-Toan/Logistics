using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class StopCargoResultConfiguration : IEntityTypeConfiguration<StopCargoResult>
{
    public void Configure(EntityTypeBuilder<StopCargoResult> builder)
    {
        builder.ToTable("stop_cargo_results", table =>
        {
            table.HasCheckConstraint("ck_stop_cargo_results_expected_quantity_1", "expected_quantity > 0");
            table.HasCheckConstraint("ck_stop_cargo_results_actual_quantity_2", "actual_quantity IS NULL OR actual_quantity >= 0");
            table.HasCheckConstraint("ck_stop_cargo_results_expected_weight_kg_3", "expected_weight_kg > 0");
            table.HasCheckConstraint("ck_stop_cargo_results_actual_weight_kg_4", "actual_weight_kg IS NULL OR actual_weight_kg >= 0");
            table.HasCheckConstraint("ck_stop_cargo_results_result_status_5", "result_status IN ('PENDING','FULL','PARTIAL','MISSING','DAMAGED','REFUSED')");
        });

        builder.HasKey(e => e.Id)
            .HasName("stop_cargo_results_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("stop_cargo_result_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.TripStopId)
            .HasColumnName("trip_stop_id");

        builder.Property(e => e.CargoLotId)
            .HasColumnName("cargo_lot_id");

        builder.Property(e => e.ExpectedQuantity)
            .HasColumnName("expected_quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.ActualQuantity)
            .HasColumnName("actual_quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.ExpectedWeightKg)
            .HasColumnName("expected_weight_kg")
            .HasPrecision(14, 3);

        builder.Property(e => e.ActualWeightKg)
            .HasColumnName("actual_weight_kg")
            .HasPrecision(14, 3);

        builder.Property(e => e.ResultStatus)
            .HasColumnName("result_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopCargoResultStatus>())
            .HasSentinel((StopCargoResultStatus)0)
            .HasDefaultValueSql("'PENDING'");

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.HasIndex(e => new { e.TripStopId, e.CargoLotId })
            .HasDatabaseName("uq_stop_cargo")
            .IsUnique();

        builder.HasOne(e => e.TripStop)
            .WithMany()
            .HasForeignKey(e => e.TripStopId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.CargoLot)
            .WithMany()
            .HasForeignKey(e => e.CargoLotId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
