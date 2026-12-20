using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerOrderTemplateLotConfiguration : IEntityTypeConfiguration<CustomerOrderTemplateLot>
{
    public void Configure(EntityTypeBuilder<CustomerOrderTemplateLot> builder)
    {
        builder.ToTable("customer_order_template_lots", table =>
        {
            table.HasCheckConstraint(
                "ck_template_lot_pickup_type",
                "pickup_stop_type = 'PICKUP'");
            table.HasCheckConstraint(
                "ck_template_lot_delivery_type",
                "delivery_stop_type = 'DELIVERY'");
            table.HasCheckConstraint(
                "customer_order_template_lots_cargo_name_check",
                "length(btrim(cargo_name)) >= 2");
            table.HasCheckConstraint(
                "customer_order_template_lots_unit_check",
                "length(btrim(unit)) >= 1");
            table.HasCheckConstraint(
                "customer_order_template_lots_quantity_check",
                "quantity > 0");
            table.HasCheckConstraint(
                "customer_order_template_lots_weight_kg_check",
                "weight_kg > 0");
            table.HasCheckConstraint(
                "ck_template_lot_distinct_stops",
                "pickup_template_stop_id <> delivery_template_stop_id");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_order_template_lots_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("template_lot_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TemplateId)
            .HasColumnName("template_id");

        builder.Property(e => e.PickupTemplateStopId)
            .HasColumnName("pickup_template_stop_id");

        builder.Property(e => e.PickupStopType)
            .HasColumnName("pickup_stop_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopType>())
            .HasSentinel((StopType)0)
            .HasDefaultValueSql("'PICKUP'");

        builder.Property(e => e.DeliveryTemplateStopId)
            .HasColumnName("delivery_template_stop_id");

        builder.Property(e => e.DeliveryStopType)
            .HasColumnName("delivery_stop_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopType>())
            .HasSentinel((StopType)0)
            .HasDefaultValueSql("'DELIVERY'");

        builder.Property(e => e.CargoName)
            .HasColumnName("cargo_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.Unit)
            .HasColumnName("unit")
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(e => e.Quantity)
            .HasColumnName("quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.WeightKg)
            .HasColumnName("weight_kg")
            .HasPrecision(14, 3);

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.HasOne(e => e.Template)
            .WithMany(t => t.Lots)
            .HasForeignKey(e => e.TemplateId)
            .HasConstraintName("customer_order_template_lots_template_id_fkey")
            .OnDelete(DeleteBehavior.Cascade);

        // Composite FKs guarantee stop ownership and stop type (PICKUP vs DELIVERY) in DDL.
        builder.HasOne(e => e.PickupStop)
            .WithMany()
            .HasForeignKey(e => new { e.TemplateId, e.PickupTemplateStopId, e.PickupStopType })
            .HasPrincipalKey(s => new { s.TemplateId, s.Id, s.StopType })
            .HasConstraintName("fk_template_lots_pickup_stop")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.DeliveryStop)
            .WithMany()
            .HasForeignKey(e => new { e.TemplateId, e.DeliveryTemplateStopId, e.DeliveryStopType })
            .HasPrincipalKey(s => new { s.TemplateId, s.Id, s.StopType })
            .HasConstraintName("fk_template_lots_delivery_stop")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
