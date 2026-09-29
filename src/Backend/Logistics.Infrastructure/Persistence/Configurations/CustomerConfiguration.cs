using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
{
    public void Configure(EntityTypeBuilder<Customer> builder)
    {
        builder.ToTable("customers", table =>
        {
            table.HasCheckConstraint("ck_customers_customer_name_1", "length(trim(customer_name)) >= 2");
            table.HasCheckConstraint("ck_customers_customer_type_2", "customer_type IN ('INDIVIDUAL','BUSINESS')");
            table.HasCheckConstraint("ck_customers_phone_3", "phone ~ '^\\+?[0-9]{9,15}$'");
            table.HasCheckConstraint("ck_customers_email_4", "email ~ '^[^[:space:]@]+@[^[:space:]@]+\\.[^[:space:]@]+$'");
            table.HasCheckConstraint("ck_customers_status_5", "status IN ('ACTIVE','INACTIVE')");
            table.HasCheckConstraint("ck_customers_row_version_6", "row_version >= 0");
            table.HasCheckConstraint("ck_customer_tax", "(customer_type = 'INDIVIDUAL' AND tax_code IS NULL) OR (customer_type = 'BUSINESS' AND tax_code ~ '^[0-9]{10}([0-9]{3})?$')");
        });

        builder.HasKey(e => e.Id)
            .HasName("customers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("customer_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.CustomerCode)
            .HasColumnName("customer_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.CustomerName)
            .HasColumnName("customer_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.Type)
            .HasColumnName("customer_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<CustomerType>());

        builder.Property(e => e.TaxCode)
            .HasColumnName("tax_code")
            .HasMaxLength(13);

        builder.Property(e => e.Phone)
            .HasColumnName("phone")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.Email)
            .HasColumnName("email")
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(e => e.EmailVerifiedAt)
            .HasColumnName("email_verified_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<CustomerStatus>())
            .HasSentinel((CustomerStatus)0)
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

        builder.HasIndex(e => e.TaxCode)
            .HasDatabaseName("ux_customers_tax")
            .IsUnique()
            .HasFilter("tax_code IS NOT NULL");
    }
}
