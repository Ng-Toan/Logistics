using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyRequestConfiguration : IEntityTypeConfiguration<IdempotencyRequest>
{
    public void Configure(EntityTypeBuilder<IdempotencyRequest> builder)
    {
        builder.ToTable("idempotency_requests", table =>
        {
            table.HasCheckConstraint("ck_idempotency_expiry", "(expires_at > created_at)");
            table.HasCheckConstraint("ck_idempotency_result", "((((processing_status)::text = 'PROCESSING'::text) AND (response_status_code IS NULL) AND (completed_at IS NULL)) OR (((processing_status)::text = ANY ((ARRAY['COMPLETED'::character varying, 'FAILED'::character varying])::text[])) AND (response_status_code IS NOT NULL) AND (completed_at >= created_at)))");
            table.HasCheckConstraint("idempotency_requests_http_method_check", "((http_method)::text = ANY ((ARRAY['POST'::character varying, 'PUT'::character varying, 'PATCH'::character varying, 'DELETE'::character varying])::text[]))");
            table.HasCheckConstraint("idempotency_requests_idempotency_key_check", "(length(TRIM(BOTH FROM idempotency_key)) >= 8)");
            table.HasCheckConstraint("idempotency_requests_processing_status_check", "((processing_status)::text = ANY ((ARRAY['PROCESSING'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying])::text[]))");
            table.HasCheckConstraint("idempotency_requests_request_hash_check", "(length(TRIM(BOTH FROM request_hash)) >= 40)");
            table.HasCheckConstraint("idempotency_requests_request_path_check", "(\"left\"((request_path)::text, 1) = '/'::text)");
            table.HasCheckConstraint("idempotency_requests_response_status_code_check", "((response_status_code >= 100) AND (response_status_code <= 599))");
        });

        builder.HasKey(e => e.Id)
            .HasName("idempotency_requests_pkey");

        builder.Property(e => e.Id)
            .HasColumnName("idempotency_request_id")
            .UseIdentityAlwaysColumn();

        builder.Property(e => e.AccountId)
            .HasColumnName("account_id");

        builder.Property(e => e.IdempotencyKey)
            .HasColumnName("idempotency_key")
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(e => e.HttpMethod)
            .HasColumnName("http_method")
            .HasMaxLength(10)
            .HasConversion(new UpperSnakeCaseEnumConverter<IdempotencyHttpMethod>());

        builder.Property(e => e.RequestPath)
            .HasColumnName("request_path")
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(e => e.RequestHash)
            .HasColumnName("request_hash")
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(e => e.ProcessingStatus)
            .HasColumnName("processing_status")
            .HasMaxLength(20)
            .HasConversion(new UpperSnakeCaseEnumConverter<IdempotencyProcessingStatus>())
            .HasSentinel((IdempotencyProcessingStatus)0)
            .HasDefaultValueSql("'PROCESSING'");

        builder.Property(e => e.ResponseStatusCode)
            .HasColumnName("response_status_code");

        builder.Property(e => e.ResponseBody)
            .HasColumnName("response_body")
            .HasColumnType("jsonb");

        builder.Property(e => e.LockedUntil)
            .HasColumnName("locked_until")
            .HasColumnType("timestamptz");

        builder.Property(e => e.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CompletedAt)
            .HasColumnName("completed_at")
            .HasColumnType("timestamptz");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(e => e.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamptz")
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(e => new { e.AccountId, e.HttpMethod, e.RequestPath, e.IdempotencyKey }, "ux_idempotency_account")
            .HasDatabaseName("ux_idempotency_account")
            .IsUnique()
            .HasFilter("(account_id IS NOT NULL)");

        builder.HasIndex(e => new { e.HttpMethod, e.RequestPath, e.IdempotencyKey }, "ux_idempotency_system")
            .HasDatabaseName("ux_idempotency_system")
            .IsUnique()
            .HasFilter("(account_id IS NULL)");

        builder.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.AccountId)
            .HasConstraintName("idempotency_requests_account_id_fkey")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
