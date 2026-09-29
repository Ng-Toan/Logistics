using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class QuotationConfiguration : IEntityTypeConfiguration<Quotation>
{
    public void Configure(EntityTypeBuilder<Quotation> builder)
    {
        builder.ToTable("quotations", table =>
        {
            table.HasCheckConstraint("ck_quotations_version_number_1", "version_number > 0");
            table.HasCheckConstraint("ck_quotations_status_2", "status IN ('DRAFT','SENT','ACCEPTED','REJECTED','REVISION_REQUESTED','EXPIRED','SUPERSEDED')");
            table.HasCheckConstraint("ck_quotations_subtotal_amount_3", "subtotal_amount >= 0");
            table.HasCheckConstraint("ck_quotations_discount_amount_4", "discount_amount >= 0");
            table.HasCheckConstraint("ck_quotations_total_amount_5", "total_amount >= 0");
            table.HasCheckConstraint("ck_quotation_total", "total_amount = subtotal_amount - discount_amount");
            table.HasCheckConstraint("ck_quotation_valid", "valid_until > created_at");
        });

        builder.HasKey(e => e.Id)
            .HasName("quotations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("quotation_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.QuotationNumber)
            .HasColumnName("quotation_number")
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.PricingRuleId)
            .HasColumnName("pricing_rule_id");

        builder.Property(e => e.VersionNumber)
            .HasColumnName("version_number");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<QuotationStatus>())
            .HasSentinel((QuotationStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.SubtotalAmount)
            .HasColumnName("subtotal_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.DiscountAmount)
            .HasColumnName("discount_amount")
            .HasPrecision(18, 2)
            .HasDefaultValueSql("0");

        builder.Property(e => e.TotalAmount)
            .HasColumnName("total_amount")
            .HasPrecision(18, 2);

        builder.Property(e => e.ValidUntil)
            .HasColumnName("valid_until")
            .HasColumnType("timestamptz");

        builder.Property(e => e.SentAt)
            .HasColumnName("sent_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.QuotationNumber)
            .HasDatabaseName("ux_quotations_quotation_number")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.VersionNumber })
            .HasDatabaseName("uq_quotation_version")
            .IsUnique();

        builder.HasOne(e => e.Request)
            .WithMany()
            .HasForeignKey(e => e.RequestId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.PricingRule)
            .WithMany()
            .HasForeignKey(e => e.PricingRuleId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
