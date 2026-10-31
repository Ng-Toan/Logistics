using Logistics.Contracts.Quotations;
namespace Logistics.Application.Quotations;
public interface IQuotationDraftService
{
    Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input, CancellationToken ct = default);
    Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input, CancellationToken ct = default);
}
