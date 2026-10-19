using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface ITransportRequestReviewService
{
    Task<TransportRequestDetailResponse> ApproveAsync(long id, ApproveTransportRequestRequest request,
        long actorAccountId, CancellationToken cancellationToken = default);
    Task<TransportRequestDetailResponse> RejectAsync(long id, RejectTransportRequestRequest request,
        long actorAccountId, CancellationToken cancellationToken = default);
    Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id, DeleteTransportRequestDraftRequest request,
        long actorAccountId, CancellationToken cancellationToken = default);
}
