using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public interface IInternalReviewDocument
{
    long Id { get; }
    long RequestId { get; }
    long? CreatedByAccountId { get; }
    int VersionNumber { get; }
    long RowVersion { get; }
    InternalReviewStatus InternalReviewStatus { get; set; }
    long? InternalReviewSubmittedBy { get; set; }
    DateTimeOffset? InternalReviewSubmittedAt { get; set; }
    long? InternalReviewDecidedBy { get; set; }
    DateTimeOffset? InternalReviewDecidedAt { get; set; }
    string? InternalReviewReturnReason { get; set; }
    bool InternalReviewLegacyRelease { get; }
}
