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
            table.HasCheckConstraint("ck_request_approval_metadata", "approved_by_account_id IS NULL OR approved_at IS NOT NULL");
            table.HasCheckConstraint("ck_request_deletion_metadata", "(deleted_at IS NULL AND deleted_by_account_id IS NULL) OR (deleted_at IS NOT NULL AND deleted_by_account_id IS NOT NULL AND status = 'DRAFT')");
            table.HasCheckConstraint("ck_request_rejection_metadata", "(rejected_at IS NULL AND rejected_by_account_id IS NULL AND rejection_reason IS NULL) OR (rejected_at IS NOT NULL AND rejected_by_account_id IS NOT NULL AND rejection_reason IS NOT NULL AND length(btrim(rejection_reason, U&'\\0009\\000A\\000B\\000C\\000D\\0020\\0085\\00A0\\1680\\2000\\2001\\2002\\2003\\2004\\2005\\2006\\2007\\2008\\2009\\200A\\2028\\2029\\202F\\205F\\3000')) > 0)");
            table.HasCheckConstraint("ck_request_cancel", "((((status)::text = 'CANCELLED'::text) AND (cancelled_at IS NOT NULL) AND (length(TRIM(BOTH FROM cancellation_reason)) > 0)) OR ((status)::text <> 'CANCELLED'::text))");
            table.HasCheckConstraint("ck_request_geo_override", "(((geographic_status)::text <> 'OVERRIDDEN'::text) OR (COALESCE(length(btrim(geographic_override_reason)), 0) > 0))");
            table.HasCheckConstraint("ck_request_parent", "((((request_type)::text = 'NORMAL'::text) AND (parent_request_id IS NULL)) OR (((request_type)::text = 'REDELIVERY'::text) AND (parent_request_id IS NOT NULL)))");
            table.HasCheckConstraint("transport_requests_geographic_status_check", "((geographic_status)::text = ANY ((ARRAY['IN_AREA'::character varying, 'OUTSIDE_WARNING'::character varying, 'OVERRIDDEN'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_request_type_check", "((request_type)::text = ANY ((ARRAY['NORMAL'::character varying, 'REDELIVERY'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_source_type_check", "((source_type)::text = ANY ((ARRAY['MANUAL'::character varying, 'EXCEL'::character varying, 'FIXED_FORM'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_status_check", "((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying, 'READY_FOR_DISPATCH'::character varying, 'DISPATCHED'::character varying, 'IN_PROGRESS'::character varying, 'COMPLETED'::character varying, 'CLOSED'::character varying, 'CANCELLED'::character varying])::text[]))");
            table.HasCheckConstraint("transport_requests_total_volume_m3_check", "(total_volume_m3 >= (0)::numeric)");
            table.HasCheckConstraint("transport_requests_total_weight_kg_check", "(total_weight_kg >= (0)::numeric)");
            table.HasCheckConstraint("ck_request_framework_normal", "framework_agreement_id IS NULL OR (request_type = 'NORMAL' AND parent_request_id IS NULL)");
            table.HasCheckConstraint("ck_request_framework_pricing_bundle", "(agreed_total_amount IS NULL AND pricing_vehicle_type_id IS NULL AND framework_price_basis IS NULL AND framework_priced_at IS NULL) OR (framework_agreement_id IS NOT NULL AND agreed_total_amount IS NOT NULL AND agreed_total_amount > 0 AND agreed_total_amount <> 'NaN'::numeric AND agreed_total_amount = trunc(agreed_total_amount) AND pricing_vehicle_type_id IS NOT NULL AND framework_price_basis IS NOT NULL AND jsonb_typeof(framework_price_basis) = 'object' AND framework_priced_at IS NOT NULL)");
        });

        builder.Property(e => e.ApprovedByAccountId).HasColumnName("approved_by_account_id");
        builder.Property(e => e.RejectedAt).HasColumnName("rejected_at").HasColumnType("timestamptz");
        builder.Property(e => e.RejectedByAccountId).HasColumnName("rejected_by_account_id");
        builder.Property(e => e.RejectionReason).HasColumnName("rejection_reason").HasColumnType("text");
        builder.Property(e => e.DeletedAt).HasColumnName("deleted_at").HasColumnType("timestamptz");
        builder.Property(e => e.DeletedByAccountId).HasColumnName("deleted_by_account_id");
        builder.Property(e => e.FrameworkAgreementId).HasColumnName("framework_agreement_id");
        builder.Property(e => e.SourceTemplateId).HasColumnName("source_template_id");
        builder.Property(e => e.AgreedTotalAmount).HasColumnName("agreed_total_amount").HasPrecision(18, 2);
        builder.Property(e => e.PricingVehicleTypeId).HasColumnName("pricing_vehicle_type_id");
        builder.Property(e => e.FrameworkPriceBasisJson).HasColumnName("framework_price_basis").HasColumnType("jsonb");
        builder.Property(e => e.FrameworkPricedAt).HasColumnName("framework_priced_at").HasColumnType("timestamptz");

        builder.HasOne(e => e.FrameworkAgreement)
            .WithMany()
            .HasForeignKey(e => e.FrameworkAgreementId)
            .HasConstraintName("transport_requests_framework_agreement_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.SourceTemplate)
            .WithMany()
            .HasForeignKey(e => e.SourceTemplateId)
            .HasConstraintName("transport_requests_source_template_id_fkey")
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.PricingVehicleType)
            .WithMany()
            .HasForeignKey(e => e.PricingVehicleTypeId)
            .HasConstraintName("transport_requests_pricing_vehicle_type_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => e.FrameworkAgreementId, "ix_transport_requests_framework_agreement")
            .HasDatabaseName("ix_transport_requests_framework_agreement")
            .HasFilter("framework_agreement_id IS NOT NULL");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.ApprovedByAccountId)
            .HasConstraintName("transport_requests_approved_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.RejectedByAccountId)
            .HasConstraintName("transport_requests_rejected_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.DeletedByAccountId)
            .HasConstraintName("transport_requests_deleted_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.Property(e => e.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.CreatedByAccountId)
            .HasConstraintName("transport_requests_created_by_account_id_fkey").OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => new { e.CreatedByAccountId, e.CreatedAt, e.Id })
            .HasDatabaseName("ix_transport_requests_creator").IsDescending(false, true, true)
            .HasFilter("deleted_at IS NULL");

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
