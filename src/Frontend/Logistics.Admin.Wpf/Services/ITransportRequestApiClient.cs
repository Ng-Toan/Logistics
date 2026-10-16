using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

public interface ITransportRequestApiClient
{
    Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query,
        CancellationToken cancellationToken = default);
    Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest request,
        CancellationToken cancellationToken = default);
    Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest request,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(
        CancellationToken cancellationToken = default);

    Task<TransportRequestDetailResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default);

    Task<TransportRequestDetailResponse> CreateDraftAsync(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default);

    Task<TransportRequestDetailResponse> UpdateDraftAsync(
        long id,
        UpdateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default);
}
