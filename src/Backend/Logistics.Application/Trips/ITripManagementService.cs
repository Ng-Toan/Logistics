using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public interface ITripManagementService
{
    Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token);
    Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token);
    Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token);
    Task<TripDetailResponse> GetAsync(long id, CancellationToken token);
    Task<TripDetailResponse> CreateAsync(CreateTripRequest input, long actorId, CancellationToken token);
    Task<TripDetailResponse> CancelFrameworkAsync(long id, CancelFrameworkTripRequest input, long actorId, CancellationToken token);
    Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, long actorId, CancellationToken token);
}
