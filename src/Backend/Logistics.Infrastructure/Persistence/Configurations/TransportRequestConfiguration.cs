using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class TransportRequestConfiguration : IEntityTypeConfiguration<TransportRequest>
{
    public void Configure(EntityTypeBuilder<TransportRequest> builder)
    {
        builder.ToTable("transport_requests", table =>
        {
            table.HasCheckConstraint("ck_transport_requests_request_type_1", "request_type IN ('STANDARD','REDELIVERY')");
            table.HasCheckConstraint("ck_transport_requests_source_type_2", "source_type IN ('MANUAL','EXCEL','FIXED_FORM')");
            table.HasCheckConstraint("ck_transport_requests_status_3", "status IN ( 'DRAFT','PENDING_REVIEW','REVISION_REQUIRED','APPROVED','QUOTED','QUOTE_ACCEPTED', 'CONTRACT_CREATED','AWAITING_DEPOSIT','READY_FOR_DISPATCH','IN_PROGRESS','COMPLETED','CANCELLED' )");
            table.HasCheckConstraint("ck_transport_requests_total_weight_kg_4", "total_weight_kg >= 0");
            table.HasCheckConstraint("ck_transport_requests_total_volume_m3_5", "total_volume_m3 >= 0");
            table.HasCheckConstraint("ck_transport_requests_geographic_status_6", "geographic_status IN ('IN_AREA','OUTSIDE_WARNING','OVERRIDDEN')");
            table.HasCheckConstraint("ck_request_parent", "(request_type = 'STANDARD' AND parent_request_id IS NULL) OR (request_type = 'REDELIVERY' AND parent_request_id IS NOT NULL)");
            table.HasCheckConstraint("ck_request_geo_override", "geographic_status <> 'OVERRIDDEN' OR length(trim(geographic_override_reason)) > 0");
            table.HasCheckConstraint("ck_request_cancel", "(status = 'CANCELLED' AND cancelled_at IS NOT NULL AND length(trim(cancellation_reason)) > 0) OR status <> 'CANCELLED'");
        });

        builder.HasKey(e => e.Id)
            .HasName("transport_requests_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("request_id")
            .ValueGeneratedOnAdd();

        builder.Property(e => e.RequestCode)
            .HasColumnName("request_code")
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(e => e.CustomerId)
            .HasColumnName("customer_id");

        builder.Property(e => e.ParentRequestId)
            .HasColumnName("parent_request_id");

        builder.Property(e => e.RequestType)
            .HasColumnName("request_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<TransportRequestType>())
            .HasSentinel((TransportRequestType)0)
            .HasDefaultValueSql("'STANDARD'");

        builder.Property(e => e.SourceType)
            .HasColumnName("source_type")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<TransportRequestSourceType>());

        builder.Property(e => e.Status)
            .HasColumnName("status")
            .HasMaxLength(30)
            .HasConversion(new UpperSnakeCaseEnumConverter<TransportRequestStatus>())
            .HasSentinel((TransportRequestStatus)0)
            .HasDefaultValueSql("'DRAFT'");

        builder.Property(e => e.TotalWeightKg)
            .HasColumnName("total_weight_kg")
            .HasPrecision(14, 3)
            .HasDefaultValueSql("0");

        builder.Property(e => e.TotalVolumeM3)
            .HasColumnName("total_volume_m3")
            .HasPrecision(14, 3)
            .HasDefaultValueSql("0");

        builder.Property(e => e.GeographicStatus)
            .HasColumnName("geographic_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<GeographicStatus>())
            .HasSentinel((GeographicStatus)0)
            .HasDefaultValueSql("'IN_AREA'");

        builder.Property(e => e.GeographicOverrideReason)
            .HasColumnName("geographic_override_reason")
            .HasColumnType("text");

        builder.Property(e => e.RequestedPickupAt)
            .HasColumnName("requested_pickup_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.RequestedDeliveryAt)
            .HasColumnName("requested_delivery_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ApprovedAt)
            .HasColumnName("approved_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CancelledAt)
            .HasColumnName("cancelled_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CancellationReason)
            .HasColumnName("cancellation_reason")
            .HasColumnType("text");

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

        builder.HasIndex(e => e.RequestCode)
            .HasDatabaseName("ux_transport_requests_request_code")
            .IsUnique();

        builder.HasIndex(e => new { e.CustomerId, e.Status, e.CreatedAt })
            .HasDatabaseName("ix_requests_customer_status")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.Customer)
            .WithMany(e => e.TransportRequests)
            .HasForeignKey(e => e.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ParentRequest)
            .WithMany(e => e.ChildRequests)
            .HasForeignKey(e => e.ParentRequestId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
