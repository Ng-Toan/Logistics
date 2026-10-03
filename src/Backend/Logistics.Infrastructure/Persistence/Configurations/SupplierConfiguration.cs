using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> builder)
    {
        builder.ToTable("suppliers", table =>
        {
            table.HasCheckConstraint("suppliers_address_check", "(length(TRIM(BOTH FROM address)) >= 5)");
            table.HasCheckConstraint("suppliers_email_check", "((email IS NULL) OR ((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\\.[^[:space:]@]+$'::text))");
            table.HasCheckConstraint("suppliers_phone_check", "((phone)::text ~ '^\\+?[0-9]{9,15}$'::text)");
            table.HasCheckConstraint("suppliers_supplier_name_check", "(length(TRIM(BOTH FROM supplier_name)) >= 2)");
        });

        builder.HasKey(e => e.Id)
            .HasName("suppliers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("supplier_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.SupplierCode)
            .HasColumnName("supplier_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.SupplierName)
            .HasColumnName("supplier_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.ContactName)
            .HasColumnName("contact_name")
            .HasMaxLength(150);

        builder.Property(e => e.Phone)
            .HasColumnName("phone")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.Email)
            .HasColumnName("email")
            .HasMaxLength(255);

        builder.Property(e => e.Address)
            .HasColumnName("address")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.IsActive)
            .HasColumnName("is_active")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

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
        // Indexes on lower(...) are created by logistics_schema_reference.sql.
    }
}
