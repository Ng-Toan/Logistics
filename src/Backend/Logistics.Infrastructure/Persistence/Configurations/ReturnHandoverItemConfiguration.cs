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
            table.HasCheckConstraint("return_handover_items_condition_check", "((condition)::text = ANY ((ARRAY['INTACT'::character varying, 'DAMAGED'::character varying, 'MISSING_PARTS'::character varying])::text[]))");
            table.HasCheckConstraint("return_handover_items_quantity_check", "(quantity > (0)::numeric)");
            table.HasCheckConstraint("return_handover_items_reason_check", "(length(TRIM(BOTH FROM reason)) > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("return_handover_items_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("return_handover_item_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => new { e.ReturnHandoverId, e.CargoLotId }, "uq_return_cargo")
            .HasDatabaseName("uq_return_cargo")
            .IsUnique();

        builder.HasOne(e => e.ReturnHandover)
            .WithMany()
            .HasForeignKey(e => e.ReturnHandoverId)
            .HasConstraintName("return_handover_items_return_handover_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.CargoLot)
            .WithMany()
            .HasForeignKey(e => e.CargoLotId)
            .HasConstraintName("return_handover_items_cargo_lot_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
