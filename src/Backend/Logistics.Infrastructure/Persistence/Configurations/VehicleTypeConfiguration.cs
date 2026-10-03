using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class VehicleTypeConfiguration : IEntityTypeConfiguration<VehicleType>
{
    public void Configure(EntityTypeBuilder<VehicleType> builder)
    {
        builder.ToTable("vehicle_types", table =>
        {
            table.HasCheckConstraint("vehicle_types_maximum_volume_m3_check", "(maximum_volume_m3 > (0)::numeric)");
            table.HasCheckConstraint("vehicle_types_maximum_weight_kg_check", "(maximum_weight_kg > (0)::numeric)");
        });

        builder.HasKey(e => e.Id)
            .HasName("vehicle_types_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("vehicle_type_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.Code)
            .HasColumnName("vehicle_type_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.Name)
            .HasColumnName("vehicle_type_name")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(e => e.MaximumWeightKg)
            .HasColumnName("maximum_weight_kg")
            .HasPrecision(12, 3);

        builder.Property(e => e.MaximumVolumeM3)
            .HasColumnName("maximum_volume_m3")
            .HasPrecision(12, 3);

        builder.Property(e => e.Description)
            .HasColumnName("description")
            .HasColumnType("text");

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
