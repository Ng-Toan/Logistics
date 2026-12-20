using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface ITransportRequestWriteService
{
    Task<TransportRequestDetailResponse> SubmitAsync(long id,
        SubmitTransportRequestRequest request, CancellationToken cancellationToken = default);
    Task<TransportRequestDetailResponse> CreateDraftAsync(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default);

    Task<TransportRequestDetailResponse> UpdateDraftAsync(
        long id,
        UpdateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default);

    Task<TransportRequestDetailResponse> CreateFromTemplateAsync(
        CreateTransportRequestFromTemplateRequest request,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null);

    Task<TransportRequestDetailResponse> CloneAsync(
        long sourceRequestId,
        CloneTransportRequestRequest request,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null);
}
