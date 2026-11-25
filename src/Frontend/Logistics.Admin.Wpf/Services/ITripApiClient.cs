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
    Task<PlanningResult> PlanningPreviewAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<TripPlanningReadResponse> PlanningAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<PlanningResult> ApplyPlanningAsync(long id, ApplyTripPlanInput input, CancellationToken token = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<IReadOnlyList<TripAssignmentHistory>> AssignmentHistoryAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task AssignAsync(long id, long driverId, long rowVersion, string basis, CancellationToken token = default) => throw new NotSupportedException();
}
