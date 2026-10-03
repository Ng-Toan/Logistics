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
            table.HasCheckConstraint("ck_request_cancel", "((((status)::text = 'CANCELLED'::text) AND (cancelled_at IS NOT NULL) AND (length(TRIM(BOTH FROM cancellation_reason)) > 0)) OR ((status)::text <> 'CANCELLED'::text))");
            table.HasCheckConstraint("ck_request_geo_override", "(((geographic_status)::text <> 'OVERRIDDEN'::text) OR (COALESCE(length(btrim(geographic_override_reason)), 0) > 0))");
            table.HasCheckConstraint("ck_request_parent", "((((request_type)::text = 'NORMAL'::text) AND (parent_request_id IS NULL)) OR (((request_type)::text = 'REDELIVERY'::text) AND (parent_request_id IS NOT NULL)))");
            table.HasCheckConstraint("transport_requests_geographic_status_check", "((geographic_status)::text = ANY ((ARRAY['IN_AREA'::character varying, 'OUTSIDE_WARNING'::character varying, 'OVERRIDDEN'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_request_type_check", "((request_type)::text = ANY ((ARRAY['NORMAL'::character varying, 'REDELIVERY'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_source_type_check", "((source_type)::text = ANY ((ARRAY['MANUAL'::character varying, 'EXCEL'::character varying, 'FIXED_FORM'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_status_check", "((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying, 'READY_FOR_DISPATCH'::character varying, 'IN_PROGRESS'::character varying, 'COMPLETED'::character varying, 'CLOSED'::character varying, 'CANCELLED'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_total_volume_m3_check", "(total_volume_m3 >= (0)::numeric)");
            table.HasCheckConstraint("transport_requests_total_weight_kg_check", "(total_weight_kg >= (0)::numeric)");
        });

        builder.HasKey(e => e.Id)
            .HasName("transport_requests_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("request_id")
            .UseIdentityAlwaysColumn();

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
            .HasDefaultValueSql("'NORMAL'");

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

        builder.HasIndex(e => e.RequestCode, "transport_requests_request_code_key")
            .HasDatabaseName("transport_requests_request_code_key")
            .IsUnique();

        builder.HasIndex(e => new { e.CustomerId, e.Status, e.CreatedAt }, "ix_requests_customer_status")
            .HasDatabaseName("ix_requests_customer_status")
            .IsDescending(false, false, true);

        builder.HasOne(e => e.Customer)
            .WithMany(e => e.TransportRequests)
            .HasForeignKey(e => e.CustomerId)
            .HasConstraintName("transport_requests_customer_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ParentRequest)
            .WithMany(e => e.ChildRequests)
            .HasForeignKey(e => e.ParentRequestId)
            .HasConstraintName("transport_requests_parent_request_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
