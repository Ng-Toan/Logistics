using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class IncidentConfiguration : IEntityTypeConfiguration<Incident>
{
    public void Configure(EntityTypeBuilder<Incident> builder)
    {
        builder.ToTable("incidents", table =>
        {
            table.HasCheckConstraint("ck_incidents_incident_type_1", "incident_type IN ('TRAFFIC','ACCIDENT','VEHICLE_BREAKDOWN','DELIVERY_FAILED','OTHER')");
            table.HasCheckConstraint("ck_incidents_severity_2", "severity IN ('LOW','MEDIUM','HIGH','CRITICAL')");
            table.HasCheckConstraint("ck_incidents_status_3", "status IN ('OPEN','IN_PROGRESS','RESOLVED')");
            table.HasCheckConstraint("ck_incidents_description_4", "length(trim(description)) > 0");
            table.HasCheckConstraint("ck_incident_resolution", "(status = 'RESOLVED' AND resolved_at IS NOT NULL AND length(trim(resolution)) > 0) OR status <> 'RESOLVED'");
        });

        builder.HasKey(e => e.Id)
            .HasName("incidents_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("incident_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.TripId)
            .HasColumnName("trip_id");

        builder.Property(e => e.TripStopId)
            .HasColumnName("trip_stop_id");

        builder.Property(e => e.ReportedByAccountId)
            .HasColumnName("reported_by_account_id");

        builder.Property(e => e.IncidentType)
            .HasColumnName("incident_type")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<IncidentType>());

        builder.Property(e => e.Severity)
            .HasColumnName("severity")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<IncidentSeverity>());

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<IncidentStatus>())
            .HasSentinel((IncidentStatus)0)
            .HasDefaultValueSql("'OPEN'");

        builder.Property(e => e.Description)
            .HasColumnName("description")
            .HasColumnType("text")
            .IsRequired();

        builder.Property(e => e.Resolution)
            .HasColumnName("resolution")
            .HasColumnType("text");

        builder.Property(e => e.ReportedAt)
            .HasColumnName("reported_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.ResolvedAt)
            .HasColumnName("resolved_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RowVersion)
            .HasColumnName("row_version")
            .IsConcurrencyToken()
            .HasDefaultValueSql("0");

        builder.HasIndex(e => new { e.TripId, e.Status, e.ReportedAt })
            .HasDatabaseName("ix_incidents_trip_status")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.TripStop)
            .WithMany()
            .HasForeignKey(e => e.TripStopId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ReportedByAccount)
            .WithMany()
            .HasForeignKey(e => e.ReportedByAccountId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
