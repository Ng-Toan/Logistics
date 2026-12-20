using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

public interface ITransportRequestApiClient
{
    Task<TransportRequestImportResult> ImportExcelAsync(string filePath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    Task<TransportRequestDetailResponse> ApproveAsync(long id, ApproveTransportRequestRequest input, CancellationToken ct=default) => throw new NotSupportedException();
    Task<TransportRequestDetailResponse> RejectAsync(long id, RejectTransportRequestRequest input, CancellationToken ct=default) => throw new NotSupportedException();
    Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id, long rowVersion, CancellationToken ct=default) => throw new NotSupportedException();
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

    Task<FastTrackPricingPreviewResponse> GetFastTrackPricingPreviewAsync(
        long requestId,
        long? vehicleTypeId = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    Task<TransportRequestDetailResponse> CreateFromTemplateAsync(
        CreateTransportRequestFromTemplateRequest request,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    Task<TransportRequestDetailResponse> CloneAsync(
        long sourceRequestId,
        CloneTransportRequestRequest request,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
