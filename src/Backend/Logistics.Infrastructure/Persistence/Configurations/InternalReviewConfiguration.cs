using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Logistics.Infrastructure.Persistence.Configurations;

internal static class InternalReviewConfiguration
{
    private const string Check = """
        internal_review_status IN ('NOT_SUBMITTED','PENDING_REVIEW','APPROVED','RETURNED')
        AND (internal_review_submitted_by IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_submitted_at IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_decided_by IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_decided_at IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_return_reason IS NOT NULL) = (internal_review_status = 'RETURNED')
        AND (internal_review_return_reason IS NULL OR length(btrim(internal_review_return_reason)) > 0)
        AND (internal_review_decided_at IS NULL OR internal_review_decided_at >= internal_review_submitted_at)
        AND (NOT internal_review_legacy_release OR internal_review_status = 'NOT_SUBMITTED')
        """;

    public static void ConfigureInternalReview<T>(this EntityTypeBuilder<T> builder)
        where T : class, IInternalReviewDocument
    {
        var name = builder.Metadata.GetTableName()!;
        builder.ToTable(table => table.HasCheckConstraint($"{name}_internal_review_status_check", Check));
        builder.Property(e => e.InternalReviewStatus).HasColumnName("internal_review_status")
            .HasMaxLength(20).HasConversion(new UpperSnakeCaseEnumConverter<InternalReviewStatus>())
            .HasDefaultValueSql("'NOT_SUBMITTED'");
        builder.Property(e => e.InternalReviewSubmittedBy).HasColumnName("internal_review_submitted_by");
        builder.Property(e => e.InternalReviewSubmittedAt).HasColumnName("internal_review_submitted_at");
        builder.Property(e => e.InternalReviewDecidedBy).HasColumnName("internal_review_decided_by");
        builder.Property(e => e.InternalReviewDecidedAt).HasColumnName("internal_review_decided_at");
        builder.Property(e => e.InternalReviewReturnReason).HasColumnName("internal_review_return_reason").HasMaxLength(4000);
        builder.Property(e => e.InternalReviewLegacyRelease).HasColumnName("internal_review_legacy_release").HasDefaultValueSql("false");
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.InternalReviewSubmittedBy)
            .HasConstraintName($"{name}_internal_review_submitted_by_fkey").OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(e => e.InternalReviewDecidedBy)
            .HasConstraintName($"{name}_internal_review_decided_by_fkey").OnDelete(DeleteBehavior.Restrict);
    }
}
