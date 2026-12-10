using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface ICoordinatedDraftWriter
{
    Task<TransportRequestDetailResponse> CreateDraftCoordinatedAsync(
        CreateTransportRequestDraftRequest request, Func<CancellationToken, Task>? before,
        Func<TransportRequestDetailResponse, CancellationToken, Task>? complete, CancellationToken cancellationToken);
}
