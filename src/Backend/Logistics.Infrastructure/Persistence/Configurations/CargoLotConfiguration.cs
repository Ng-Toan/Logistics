using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CargoLotConfiguration : IEntityTypeConfiguration<CargoLot>
{
    public void Configure(EntityTypeBuilder<CargoLot> builder)
    {
        builder.ToTable("cargo_lots", table =>
        {
            table.HasCheckConstraint("ck_cargo_lots_quantity_1", "quantity > 0");
            table.HasCheckConstraint("ck_cargo_lots_weight_kg_2", "weight_kg > 0");
            table.HasCheckConstraint("ck_cargo_lots_volume_m3_3", "volume_m3 IS NULL OR volume_m3 > 0");
            table.HasCheckConstraint("ck_cargo_lots_declared_value_4", "declared_value IS NULL OR declared_value >= 0");
            table.HasCheckConstraint("ck_cargo_different_stops", "pickup_stop_id <> delivery_stop_id");
        });

        builder.HasKey(e => e.Id)
            .HasName("cargo_lots_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("cargo_lot_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.PickupStopId)
            .HasColumnName("pickup_stop_id");

        builder.Property(e => e.DeliveryStopId)
            .HasColumnName("delivery_stop_id");

        builder.Property(e => e.OriginCargoLotId)
            .HasColumnName("origin_cargo_lot_id");

        builder.Property(e => e.CargoCode)
            .HasColumnName("cargo_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.CargoName)
            .HasColumnName("cargo_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.Quantity)
            .HasColumnName("quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.Unit)
            .HasColumnName("unit")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.WeightKg)
            .HasColumnName("weight_kg")
            .HasPrecision(14, 3);

        builder.Property(e => e.VolumeM3)
            .HasColumnName("volume_m3")
            .HasPrecision(14, 3);

        builder.Property(e => e.DeclaredValue)
            .HasColumnName("declared_value")
            .HasPrecision(18, 2);

        builder.Property(e => e.HandlingNote)
            .HasColumnName("handling_note")
            .HasColumnType("text");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.RequestId, e.CargoCode })
            .HasDatabaseName("uq_cargo_code")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.PickupStopId, e.DeliveryStopId })
            .HasDatabaseName("ix_cargo_request");

        builder.HasOne(e => e.Request)
            .WithMany(e => e.CargoLots)
            .HasForeignKey(e => e.RequestId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.PickupStop)
            .WithMany(e => e.PickupCargoLots)
            .HasForeignKey(e => e.PickupStopId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.DeliveryStop)
            .WithMany(e => e.DeliveryCargoLots)
            .HasForeignKey(e => e.DeliveryStopId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.OriginCargoLot)
            .WithMany(e => e.DerivedCargoLots)
            .HasForeignKey(e => e.OriginCargoLotId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
