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
            table.HasCheckConstraint("ck_incident_resolution", "((((status)::text = 'RESOLVED'::text) AND (resolved_at IS NOT NULL) AND (length(TRIM(BOTH FROM resolution)) > 0)) OR ((status)::text <> 'RESOLVED'::text))");
            table.HasCheckConstraint("incidents_description_check", "(length(TRIM(BOTH FROM description)) > 0)");
            table.HasCheckConstraint("incidents_incident_type_check", "((incident_type)::text = ANY ((ARRAY['TRAFFIC'::character varying, 'ACCIDENT'::character varying, 'VEHICLE_BREAKDOWN'::character varying, 'DELIVERY_FAILED'::character varying, 'OTHER'::character varying])::text[]))");
            table.HasCheckConstraint("incidents_severity_check", "((severity)::text = ANY ((ARRAY['LOW'::character varying, 'MEDIUM'::character varying, 'HIGH'::character varying, 'CRITICAL'::character varying])::text[]))");
            table.HasCheckConstraint("incidents_status_check", "((status)::text = ANY ((ARRAY['OPEN'::character varying, 'IN_PROGRESS'::character varying, 'RESOLVED'::character varying])::text[]))");
        });

        builder.HasKey(e => e.Id)
            .HasName("incidents_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("incident_id")
            .UseIdentityAlwaysColumn();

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
            .HasDefaultValueSql("0")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(e => new { e.TripId, e.Status, e.ReportedAt }, "ix_incidents_trip_status")
            .HasDatabaseName("ix_incidents_trip_status")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.Trip)
            .WithMany()
            .HasForeignKey(e => e.TripId)
            .HasConstraintName("incidents_trip_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.TripStop)
            .WithMany()
            .HasForeignKey(e => e.TripStopId)
            .HasConstraintName("incidents_trip_stop_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ReportedByAccount)
            .WithMany()
            .HasForeignKey(e => e.ReportedByAccountId)
            .HasConstraintName("incidents_reported_by_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
