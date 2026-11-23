using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;

namespace Logistics.Application.Staff;

public enum InternalReviewAction
{
    Submit,
    Approve,
    Return
}

public interface IInternalReviewService
{
    Task<QuotationDetailResponse> ReviewQuotationAsync(long id, long version,
        InternalReviewAction action, string? reason, CancellationToken ct);
    Task<ContractDetail> ReviewContractAsync(long id, long version,
        InternalReviewAction action, string? reason, CancellationToken ct);
}
