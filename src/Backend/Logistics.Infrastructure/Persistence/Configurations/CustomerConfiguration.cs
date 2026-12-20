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
            table.HasCheckConstraint("ck_customer_tax", "((((customer_type)::text = 'INDIVIDUAL'::text) AND (tax_code IS NULL)) OR (((customer_type)::text = 'BUSINESS'::text) AND ((tax_code)::text ~ '^[0-9]{10}([0-9]{3})?$'::text)))");
            table.HasCheckConstraint("customers_customer_name_check", "(length(TRIM(BOTH FROM customer_name)) >= 2)");
            table.HasCheckConstraint("customers_customer_type_check", "((customer_type)::text = ANY ((ARRAY['INDIVIDUAL'::character varying, 'BUSINESS'::character varying])::text[]))");
            table.HasCheckConstraint("customers_email_check", "((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\\.[^[:space:]@]+$'::text)");
            table.HasCheckConstraint("customers_phone_check", "((phone)::text ~ '^\\+?[0-9]{9,15}$'::text)");
            table.HasCheckConstraint("customers_row_version_check", "(row_version >= 0)");
        });

        builder.Property(e => e.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("customers_created_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.HasKey(e => e.Id)
            .HasName("customers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("customer_id")
            .UseIdentityAlwaysColumn();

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

        builder.Property(e => e.IsActive)
            .HasColumnName("is_active")
            .HasSentinel(true)
            .HasDefaultValueSql("true");

        builder.Property(e => e.IsRegular)
            .HasColumnName("is_regular")
            .HasSentinel(false)
            .HasDefaultValueSql("false");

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

        builder.HasIndex(e => e.TaxCode, "ux_customers_tax")
            .HasDatabaseName("ux_customers_tax")
            .IsUnique()
            .HasFilter("(tax_code IS NOT NULL)");

        // Indexes on lower(...) are created by logistics_schema_reference.sql.
    }
}
