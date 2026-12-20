using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerOrderTemplateConfiguration : IEntityTypeConfiguration<CustomerOrderTemplate>
{
    public void Configure(EntityTypeBuilder<CustomerOrderTemplate> builder)
    {
        builder.ToTable("customer_order_templates", table =>
        {
            table.HasCheckConstraint(
                "customer_order_templates_template_name_check",
                "length(btrim(template_name)) >= 2");
            table.HasCheckConstraint(
                "customer_order_templates_row_version_check",
                "row_version >= 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_order_templates_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("template_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.TemplateCode)
            .HasColumnName("template_code")
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(e => e.TemplateName)
            .HasColumnName("template_name")
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(e => e.DefaultVehicleTypeId)
            .HasColumnName("default_vehicle_type_id");

        builder.Property(e => e.UseFrameworkAgreementByDefault)
            .HasColumnName("use_framework_agreement_by_default")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.Property(e => e.IsActive)
            .HasColumnName("is_active")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.CreatedByAccountId)
            .HasColumnName("created_by_account_id");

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

        builder.HasIndex(e => e.TemplateCode, "customer_order_templates_template_code_key")
            .IsUnique();

        builder.HasIndex(e => new { e.CustomerId, e.IsActive }, "ix_order_templates_customer_active");

        builder.HasOne(e => e.Customer)
            .WithMany()
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("customer_order_templates_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.DefaultVehicleType)
            .WithMany()
            .HasForeignKey(e => e.DefaultVehicleTypeId)
            .HasConstraintName("customer_order_templates_default_vehicle_type_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("customer_order_templates_created_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
