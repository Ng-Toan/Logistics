using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerSavedAddressConfiguration : IEntityTypeConfiguration<CustomerSavedAddress>
{
    public void Configure(EntityTypeBuilder<CustomerSavedAddress> builder)
    {
        builder.ToTable("customer_saved_addresses", table =>
        {
            table.HasCheckConstraint(
                "customer_saved_addresses_label_check",
                "length(btrim(label)) >= 2");
            table.HasCheckConstraint(
                "customer_saved_addresses_default_stop_type_check",
                "default_stop_type IS NULL OR default_stop_type IN ('PICKUP', 'DELIVERY')");
            table.HasCheckConstraint(
                "customer_saved_addresses_address_check",
                "length(btrim(address)) >= 5");
            table.HasCheckConstraint(
                "customer_saved_addresses_latitude_check",
                "latitude >= -90 AND latitude <= 90");
            table.HasCheckConstraint(
                "customer_saved_addresses_longitude_check",
                "longitude >= -180 AND longitude <= 180");
            table.HasCheckConstraint(
                "customer_saved_addresses_contact_name_check",
                "length(btrim(contact_name)) >= 2");
            table.HasCheckConstraint(
                "customer_saved_addresses_contact_phone_check",
                "contact_phone ~ '^\\+?[0-9]{9,15}$'");
            table.HasCheckConstraint(
                "customer_saved_addresses_default_handling_provider_check",
                "default_handling_provider IN ('CUSTOMER', 'COMPANY')");
            table.HasCheckConstraint(
                "customer_saved_addresses_row_version_check",
                "row_version >= 0");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_saved_addresses_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("saved_address_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.Label)
            .HasColumnName("label")
            .HasMaxLength(120)
            .IsRequired();

        builder.Property(e => e.DefaultStopType)
            .HasColumnName("default_stop_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<StopType>());

        builder.Property(e => e.Address)
            .HasColumnName("address")
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(e => e.Latitude)
            .HasColumnName("latitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.Longitude)
            .HasColumnName("longitude")
            .HasPrecision(9, 6);

        builder.Property(e => e.LocationConfirmedAt)
            .HasColumnName("location_confirmed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ContactName)
            .HasColumnName("contact_name")
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(e => e.ContactPhone)
            .HasColumnName("contact_phone")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.DefaultHandlingProvider)
            .HasColumnName("default_handling_provider")
            .HasMaxLength(20)
            .IsRequired();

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

        builder.HasIndex(e => new { e.CustomerId, e.IsActive }, "ix_saved_addresses_customer_active");

        builder.HasOne(e => e.Customer)
            .WithMany()
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("customer_saved_addresses_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("customer_saved_addresses_created_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
