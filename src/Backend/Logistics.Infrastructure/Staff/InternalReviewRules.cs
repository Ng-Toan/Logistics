using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Staff;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Infrastructure.Staff;

internal static class InternalReviewRules
{
    public static string Code(InternalReviewStatus status) => status switch
    {
        InternalReviewStatus.NotSubmitted => "NOT_SUBMITTED",
        InternalReviewStatus.PendingReview => "PENDING_REVIEW",
        InternalReviewStatus.Approved => "APPROVED",
        InternalReviewStatus.Returned => "RETURNED",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static InternalReviewInfo Summary(IInternalReviewDocument document) => new(
        Code(document.InternalReviewStatus), document.CreatedByAccountId, document.InternalReviewSubmittedBy,
        document.InternalReviewSubmittedAt, document.InternalReviewDecidedBy, document.InternalReviewDecidedAt,
        document.InternalReviewReturnReason, document.InternalReviewLegacyRelease);

    public static void PrepareEdit(IInternalReviewDocument document)
    {
        if (document.InternalReviewStatus == InternalReviewStatus.PendingReview)
            throw new ConflictException("Bản nháp đang chờ duyệt nội bộ.");
        if (document.InternalReviewStatus != InternalReviewStatus.Approved) return;
        document.InternalReviewStatus = InternalReviewStatus.NotSubmitted;
        document.InternalReviewSubmittedBy = null;
        document.InternalReviewSubmittedAt = null;
        document.InternalReviewDecidedBy = null;
        document.InternalReviewDecidedAt = null;
        document.InternalReviewReturnReason = null;
    }

    public static void RequireApproved(InternalReviewStatus status)
    {
        if (status != InternalReviewStatus.Approved)
            throw new ConflictException("Phiên bản này phải được Admin duyệt nội bộ trước khi phát hành.");
    }
}
