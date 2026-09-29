using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class QuotationChargeItemConfiguration : IEntityTypeConfiguration<QuotationChargeItem>
{
    public void Configure(EntityTypeBuilder<QuotationChargeItem> builder)
    {
        builder.ToTable("quotation_charge_items", table =>
        {
            table.HasCheckConstraint("ck_quotation_charge_items_charge_type_1", "charge_type IN ('WEIGHT','MINIMUM','OUTSIDE_AREA','EXTRA_STOP','SPECIAL_HANDLING','DISCOUNT','ADJUSTMENT')");
            table.HasCheckConstraint("ck_quotation_charge_items_quantity_2", "quantity > 0");
            table.HasCheckConstraint("ck_quotation_charge_items_sequence_number_3", "sequence_number > 0");
            table.HasCheckConstraint("ck_quote_charge_amount", "amount = quantity * unit_price");
        });

        builder.HasKey(e => e.Id)
            .HasName("quotation_charge_items_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("quotation_charge_item_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.QuotationId)
            .HasColumnName("quotation_id");

        builder.Property(e => e.ChargeType)
            .HasColumnName("charge_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<QuotationChargeType>());

        builder.Property(e => e.Description)
            .HasColumnName("description")
            .HasMaxLength(250)
            .IsRequired();

        builder.Property(e => e.Quantity)
            .HasColumnName("quantity")
            .HasPrecision(14, 3);

        builder.Property(e => e.UnitPrice)
            .HasColumnName("unit_price")
            .HasPrecision(18, 2);

        builder.Property(e => e.Amount)
            .HasColumnName("amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.SequenceNumber)
            .HasColumnName("sequence_number");

        builder.HasIndex(e => new { e.QuotationId, e.SequenceNumber })
            .HasDatabaseName("uq_quote_charge_sequence")
            .IsUnique();

        builder.HasOne(e => e.Quotation)
            .WithMany()
            .HasForeignKey(e => e.QuotationId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
