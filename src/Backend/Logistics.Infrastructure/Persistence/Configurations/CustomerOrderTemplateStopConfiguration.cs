using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class CustomerOrderTemplateStopConfiguration : IEntityTypeConfiguration<CustomerOrderTemplateStop>
{
    public void Configure(EntityTypeBuilder<CustomerOrderTemplateStop> builder)
    {
        builder.ToTable("customer_order_template_stops", table =>
        {
            table.HasCheckConstraint(
                "customer_order_template_stops_sequence_number_check",
                "sequence_number > 0");
            table.HasCheckConstraint(
                "customer_order_template_stops_stop_type_check",
                "stop_type IN ('PICKUP', 'DELIVERY')");
            table.HasCheckConstraint(
                "customer_order_template_stops_address_check",
                "length(btrim(address)) >= 5");
            table.HasCheckConstraint(
                "customer_order_template_stops_latitude_check",
                "latitude >= -90 AND latitude <= 90");
            table.HasCheckConstraint(
                "customer_order_template_stops_longitude_check",
                "longitude >= -180 AND longitude <= 180");
            table.HasCheckConstraint(
                "customer_order_template_stops_contact_name_check",
                "length(btrim(contact_name)) >= 2");
            table.HasCheckConstraint(
                "customer_order_template_stops_contact_phone_check",
                "contact_phone ~ '^\\+?[0-9]{9,15}$'");
            table.HasCheckConstraint(
                "customer_order_template_stops_handling_provider_check",
                "handling_provider IN ('CUSTOMER', 'COMPANY')");
        });

        builder.HasKey(e => e.Id)
            .HasName("customer_order_template_stops_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("template_stop_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.TemplateId)
            .HasColumnName("template_id");

        builder.Property(e => e.SavedAddressId)
            .HasColumnName("saved_address_id");

        builder.Property(e => e.SequenceNumber)
            .HasColumnName("sequence_number");

        builder.Property(e => e.StopType)
            .HasColumnName("stop_type")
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

        builder.Property(e => e.HandlingProvider)
            .HasColumnName("handling_provider")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasColumnType("text");

        builder.HasAlternateKey(e => new { e.TemplateId, e.Id, e.StopType })
            .HasName("uq_template_stops_id_type");

        builder.HasIndex(e => new { e.TemplateId, e.SequenceNumber }, "uq_template_stops_sequence")
            .IsUnique();

        builder.HasOne(e => e.Template)
            .WithMany(t => t.Stops)
            .HasForeignKey(e => e.TemplateId)
            .HasConstraintName("customer_order_template_stops_template_id_fkey")
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.SavedAddress)
            .WithMany()
            .HasForeignKey(e => e.SavedAddressId)
            .HasConstraintName("customer_order_template_stops_saved_address_id_fkey")
            .OnDelete(DeleteBehavior.SetNull);
    }
}
