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
            table.HasCheckConstraint("ck_quote_whole_vnd", "unit_price = trunc(unit_price) AND amount = trunc(amount)");
            table.HasCheckConstraint("ck_quote_charge_amount", "amount = round(quantity * unit_price, 0)");
            table.HasCheckConstraint("quotation_charge_items_charge_type_check", "((charge_type)::text = ANY ((ARRAY['WEIGHT'::character varying, 'MINIMUM'::character varying, 'OUTSIDE_AREA'::character varying, 'EXTRA_STOP'::character varying, 'SPECIAL_HANDLING'::character varying, 'DISCOUNT'::character varying, 'ADJUSTMENT'::character varying, 'TRIP_FARE'::character varying])::text[]))");
            table.HasCheckConstraint("quotation_charge_items_quantity_check", "(quantity > (0)::numeric)");
            table.HasCheckConstraint("quotation_charge_items_sequence_number_check", "(sequence_number > 0)");
        });

        builder.HasKey(e => e.Id)
            .HasName("quotation_charge_items_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("quotation_charge_item_id")
            .UseIdentityAlwaysColumn();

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

        builder.HasIndex(e => new { e.QuotationId, e.SequenceNumber }, "uq_quote_charge_sequence")
            .HasDatabaseName("uq_quote_charge_sequence")
            .IsUnique();

        builder.HasOne(e => e.Quotation)
            .WithMany()
            .HasForeignKey(e => e.QuotationId)
            .HasConstraintName("quotation_charge_items_quotation_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
