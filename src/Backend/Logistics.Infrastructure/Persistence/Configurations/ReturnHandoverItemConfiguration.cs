using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class ReturnHandoverItemConfiguration : IEntityTypeConfiguration<ReturnHandoverItem>
{
    public void Configure(EntityTypeBuilder<ReturnHandoverItem> builder)
    {
        builder.ToTable("return_handover_items", table =>
        {
            table.HasCheckConstraint("ck_return_handover_items_quantity_1", "quantity > 0");
            table.HasCheckConstraint("ck_return_handover_items_condition_2", "condition IN ('INTACT','DAMAGED','MISSING_PARTS')");
            table.HasCheckConstraint("ck_return_handover_items_reason_3", "length(trim(reason)) > 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("return_handover_items_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("return_handover_item_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.ReturnHandoverId)
            .HasColumnName("return_handover_id");

        builder.Property(e => e.CargoLotId)
            .HasColumnName("cargo_lot_id");

        builder.Property(e => e.Quantity)
            .HasColumnName("quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.Condition)
            .HasColumnName("condition")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<ReturnItemCondition>());

        builder.Property(e => e.Reason)
            .HasColumnName("reason")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.HasIndex(e => new { e.ReturnHandoverId, e.CargoLotId })
            .HasDatabaseName("uq_return_cargo")
            .IsUnique();

        builder.HasOne(e => e.ReturnHandover)
            .WithMany()
            .HasForeignKey(e => e.ReturnHandoverId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.CargoLot)
            .WithMany()
            .HasForeignKey(e => e.CargoLotId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
