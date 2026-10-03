using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class PricingRuleConfiguration : IEntityTypeConfiguration<PricingRule>
{
    public void Configure(EntityTypeBuilder<PricingRule> builder)
    {
        builder.ToTable("pricing_rules", table =>
        {
            table.HasCheckConstraint("ck_pricing_period", "((effective_to IS NULL) OR (effective_to > effective_from))");
            table.HasCheckConstraint("pricing_rules_extra_stop_charge_check", "(extra_stop_charge >= (0)::numeric)");
            table.HasCheckConstraint("pricing_rules_minimum_charge_check", "(minimum_charge >= (0)::numeric)");
            table.HasCheckConstraint("pricing_rules_outside_area_surcharge_check", "(outside_area_surcharge >= (0)::numeric)");
            table.HasCheckConstraint("pricing_rules_price_per_kg_check", "(price_per_kg >= (0)::numeric)");
        });

        builder.HasKey(e => e.Id)
            .HasName("pricing_rules_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("pricing_rule_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.RuleCode)
            .HasColumnName("rule_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.PricePerKg)
            .HasColumnName("price_per_kg")
            .HasPrecision(18, 2);

        builder.Property(e => e.MinimumCharge)
            .HasColumnName("minimum_charge")
            .HasPrecision(18, 2)
            .HasDefaultValueSql("0");

        builder.Property(e => e.OutsideAreaSurcharge)
            .HasColumnName("outside_area_surcharge")
            .HasPrecision(18, 2)
            .HasDefaultValueSql("0");

        builder.Property(e => e.ExtraStopCharge)
            .HasColumnName("extra_stop_charge")
            .HasPrecision(18, 2)
            .HasDefaultValueSql("0");

        builder.Property(e => e.EffectiveFrom)
            .HasColumnName("effective_from")
            .HasColumnType("timestamptz");

        builder.Property(e => e.EffectiveTo)
            .HasColumnName("effective_to")
            .HasColumnType("timestamptz");

        builder.Property(e => e.IsActive)
            .HasColumnName("is_active")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => e.RuleCode, "pricing_rules_rule_code_key")
            .HasDatabaseName("pricing_rules_rule_code_key")
            .IsUnique();
    }
}
