using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface ITransportRequestReadService
{
    Task<TransportRequestPageResponse> GetPageAsync(
        TransportRequestListQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(
        CancellationToken cancellationToken = default);
    Task<TransportRequestDetailResponse> GetByIdAsync(
        long id, CancellationToken cancellationToken = default);
}
