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
            table.HasCheckConstraint("cargo_lots_declared_value_check", "((declared_value IS NULL) OR (declared_value >= (0)::numeric))");
            table.HasCheckConstraint("cargo_lots_quantity_check", "(quantity > (0)::numeric)");
            table.HasCheckConstraint("cargo_lots_volume_m3_check", "((volume_m3 IS NULL) OR (volume_m3 > (0)::numeric))");
            table.HasCheckConstraint("cargo_lots_weight_kg_check", "(weight_kg > (0)::numeric)");
            table.HasCheckConstraint("ck_cargo_different_stops", "(pickup_stop_id <> delivery_stop_id)");
            table.HasCheckConstraint("ck_cargo_supplement_source", "(((origin_cargo_lot_id IS NULL) AND (supplement_source IS NULL) AND (supplier_stock_confirmed_at IS NULL)) OR ((origin_cargo_lot_id IS NOT NULL) AND (supplement_source IS NOT NULL) AND (((supplement_source)::text = 'UNCOLLECTED'::text) OR (((supplement_source)::text = 'WAREHOUSE_RETURN'::text) AND (supplier_stock_confirmed_at IS NULL)))))");
        });

        builder.HasKey(e => e.Id)
            .HasName("cargo_lots_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("cargo_lot_id")
            .UseIdentityAlwaysColumn();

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

        builder.Property(e => e.SupplementSource)
            .HasColumnName("supplement_source")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<SupplementSource>());

        builder.Property(e => e.SupplierStockConfirmedAt)
            .HasColumnName("supplier_stock_confirmed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.RequestId, e.CargoCode }, "uq_cargo_code")
            .HasDatabaseName("uq_cargo_code")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.PickupStopId, e.DeliveryStopId }, "ix_cargo_request")
            .HasDatabaseName("ix_cargo_request");

        builder.HasOne(e => e.Request)
            .WithMany(e => e.CargoLots)
            .HasForeignKey(e => e.RequestId)
            .HasConstraintName("cargo_lots_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.PickupStop)
            .WithMany(e => e.PickupCargoLots)
            .HasForeignKey(e => e.PickupStopId)
            .HasConstraintName("cargo_lots_pickup_stop_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.DeliveryStop)
            .WithMany(e => e.DeliveryCargoLots)
            .HasForeignKey(e => e.DeliveryStopId)
            .HasConstraintName("cargo_lots_delivery_stop_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.OriginCargoLot)
            .WithMany(e => e.DerivedCargoLots)
            .HasForeignKey(e => e.OriginCargoLotId)
            .HasConstraintName("cargo_lots_origin_cargo_lot_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
