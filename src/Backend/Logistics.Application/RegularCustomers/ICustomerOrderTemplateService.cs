using Logistics.Contracts.RegularCustomers;

namespace Logistics.Application.RegularCustomers;

public interface ICustomerOrderTemplateService
{
    Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetListAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> GetByIdAsync(
        long customerId,
        long templateId,
        bool includeInactive = true,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> CreateAsync(
        long customerId,
        UpsertOrderTemplateRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task<OrderTemplateDetailResponse> UpdateAsync(
        long customerId,
        long templateId,
        UpsertOrderTemplateRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default);

    Task DeactivateAsync(
        long customerId,
        long templateId,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default);
}
