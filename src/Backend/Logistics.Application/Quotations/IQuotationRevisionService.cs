using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public interface IQuotationRevisionService
{
    Task<QuotationRevisionContext> ContextAsync(long id, CancellationToken cancellationToken);
    Task<QuotationDetailResponse> CreateAsync(long id, long authenticatedAdminId,
        CreateQuotationRevisionRequest input, CancellationToken cancellationToken);
}
