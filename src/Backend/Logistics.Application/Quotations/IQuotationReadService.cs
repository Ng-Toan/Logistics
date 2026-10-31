using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public interface IQuotationReadService
{
    Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page, CancellationToken ct = default);
    Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query, CancellationToken cancellationToken = default);
    Task<QuotationDetailResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default);
}
