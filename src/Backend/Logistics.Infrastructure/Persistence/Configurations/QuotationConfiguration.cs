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
        builder.Property(e => e.DocumentBrandingJson).HasColumnName("document_branding").HasColumnType("jsonb");
        builder.ToTable("quotations", table =>
        {
            table.HasCheckConstraint("ck_quotation_whole_vnd", "subtotal_amount = trunc(subtotal_amount) AND total_amount = trunc(total_amount) AND discount_amount = 0");
            table.HasCheckConstraint("ck_quotation_total", "(total_amount = (subtotal_amount - discount_amount))");
            table.HasCheckConstraint("ck_quotation_route_price_basis", "route_price_basis IS NULL OR jsonb_typeof(route_price_basis) = 'object'");
            table.HasCheckConstraint("ck_quotation_valid", "(valid_until > created_at)");
            table.HasCheckConstraint("quotations_discount_amount_check", "(discount_amount >= (0)::numeric)");
            table.HasCheckConstraint("quotations_status_check", "((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'SENT'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying, 'SUPERSEDED'::character varying])::text[]))");
            table.HasCheckConstraint("quotations_subtotal_amount_check", "(subtotal_amount >= (0)::numeric)");
            table.HasCheckConstraint("quotations_total_amount_check", "(total_amount >= (0)::numeric)");
            table.HasCheckConstraint("quotations_version_number_check", "(version_number > 0)");
        });

        builder.ConfigureInternalReview();
        builder.Property(e => e.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("quotations_created_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.HasKey(e => e.Id)
            .HasName("quotations_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("quotation_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.QuotationNumber)
            .HasColumnName("quotation_number")
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(e => e.RequestId)
            .HasColumnName("request_id");

        builder.Property(e => e.PricingRuleId)
            .HasColumnName("pricing_rule_id")
            .IsRequired(false);

        builder.Property(e => e.RoutePriceBasisJson).HasColumnName("route_price_basis").HasColumnType("jsonb");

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
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => e.QuotationNumber, "quotations_quotation_number_key")
            .HasDatabaseName("quotations_quotation_number_key")
            .IsUnique();

        builder.HasIndex(e => new { e.RequestId, e.VersionNumber }, "uq_quotation_version")
            .HasDatabaseName("uq_quotation_version")
            .IsUnique();

        builder.HasOne(e => e.Request)
            .WithMany()
            .HasForeignKey(e => e.RequestId)
            .HasConstraintName("quotations_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.PricingRule)
            .WithMany()
            .HasForeignKey(e => e.PricingRuleId)
            .HasConstraintName("quotations_pricing_rule_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
