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
            table.HasCheckConstraint("ck_suppliers_supplier_name_1", "length(trim(supplier_name)) >= 2");
            table.HasCheckConstraint("ck_suppliers_phone_2", "phone ~ '^\\+?[0-9]{9,15}$'");
            table.HasCheckConstraint("ck_suppliers_email_3", "email IS NULL OR email ~ '^[^[:space:]@]+@[^[:space:]@]+\\.[^[:space:]@]+$'");
            table.HasCheckConstraint("ck_suppliers_address_4", "length(trim(address)) >= 5");
            table.HasCheckConstraint("ck_suppliers_status_5", "status IN ('ACTIVE','INACTIVE')");
        });

        builder.HasKey(e => e.Id)
            .HasName("suppliers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("supplier_id")
            .ValueGeneratedOnAdd();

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

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<SupplierStatus>())
            .HasSentinel((SupplierStatus)0)
            .HasDefaultValueSql("'ACTIVE'");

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
    }
}
