using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Services;

public interface ITripApiClient
{
    Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default);
    Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default);
    Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default);
    Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default);
    Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default);
    Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default);
}
