using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class DriverConfiguration : IEntityTypeConfiguration<Driver>
{
    public void Configure(EntityTypeBuilder<Driver> builder)
    {
        builder.ToTable("drivers", table =>
        {
            table.HasCheckConstraint("ck_drivers_full_name_1", "length(trim(full_name)) >= 2");
            table.HasCheckConstraint("ck_drivers_phone_2", "phone ~ '^\\+?[0-9]{9,15}$'");
            table.HasCheckConstraint("ck_drivers_employment_status_3", "employment_status IN ('ACTIVE','ON_LEAVE','TERMINATED')");
            table.HasCheckConstraint("ck_drivers_readiness_4", "readiness IN ('NOT_READY','UNAVAILABLE','READY')");
            table.HasCheckConstraint("ck_driver_vehicle_ready", "vehicle_type_id IS NOT NULL OR readiness = 'NOT_READY'");
            table.HasCheckConstraint("ck_driver_employment_ready", "employment_status = 'ACTIVE' OR readiness = 'NOT_READY'");
            table.HasCheckConstraint("ck_driver_termination", "(employment_status = 'TERMINATED' AND terminated_at IS NOT NULL AND hired_at IS NOT NULL AND terminated_at >= hired_at) OR (employment_status <> 'TERMINATED' AND terminated_at IS NULL)");
        });

        builder.HasKey(e => e.Id)
            .HasName("drivers_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("driver_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.AccountId)
            .HasColumnName("account_id");

        builder.Property(e => e.VehicleTypeId)
            .HasColumnName("vehicle_type_id");

        builder.Property(e => e.DriverCode)
            .HasColumnName("driver_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.FullName)
            .HasColumnName("full_name")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(e => e.Phone)
            .HasColumnName("phone")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.Email)
            .HasColumnName("email")
            .HasMaxLength(255);

        builder.Property(e => e.LicenseNumber)
            .HasColumnName("license_number")
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(e => e.LicenseExpiresAt)
            .HasColumnName("license_expires_at")
            .HasColumnType("date");

        builder.Property(e => e.EmploymentStatus)
            .HasColumnName("employment_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<DriverEmploymentStatus>())
            .HasSentinel((DriverEmploymentStatus)0)
            .HasDefaultValueSql("'ACTIVE'");

        builder.Property(e => e.Readiness)
            .HasColumnName("readiness")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<DriverReadinessStatus>())
            .HasSentinel((DriverReadinessStatus)0)
            .HasDefaultValueSql("'NOT_READY'");

        builder.Property(e => e.HiredAt)
            .HasColumnName("hired_at")
            .HasColumnType("date");

        builder.Property(e => e.TerminatedAt)
            .HasColumnName("terminated_at")
            .HasColumnType("date");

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

        builder.HasIndex(e => e.AccountId)
            .HasDatabaseName("ux_drivers_account_id")
            .IsUnique();

        builder.HasIndex(e => e.Phone)
            .HasDatabaseName("ux_drivers_phone")
            .IsUnique();

        builder.HasIndex(e => new { e.EmploymentStatus, e.Readiness, e.VehicleTypeId })
            .HasDatabaseName("ix_drivers_availability");

        builder.HasOne(e => e.Account)
            .WithOne(e => e.Driver)
            .HasForeignKey<Driver>(e => e.AccountId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.VehicleType)
            .WithMany(e => e.Drivers)
            .HasForeignKey(e => e.VehicleTypeId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
