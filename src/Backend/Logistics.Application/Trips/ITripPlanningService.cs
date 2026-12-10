using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public interface ITripPlanningService
{
    Task<PlanningResult> PreviewRequestAsync(long requestId, DateTimeOffset? start, CancellationToken token);
    Task<RequestRouteSuggestion> SuggestRequestRouteAsync(long requestId, CancellationToken token);
    Task<IReadOnlyList<DriverPlanningResult>> RequestCandidatesAsync(long requestId, DateTimeOffset? start, CancellationToken token);
    Task<PlanningResult> PreviewTripAsync(long tripId, CancellationToken token);
    Task<TripPlanningReadResponse> ReadTripPlanAsync(long tripId, CancellationToken token);
    Task<PlanningResult> ApplyAsync(long tripId, ApplyTripPlanInput input, long actorId, CancellationToken token);
    Task<AssignedReplanPreview> PreviewAssignedAsync(long tripId, DateTimeOffset start, long actorId, CancellationToken token);
    Task<PlanningResult> ReplanAssignedAsync(long tripId, AssignedReplanInput input, long actorId, CancellationToken token);
    Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long tripId, CancellationToken token);
    Task<IReadOnlyList<TripAssignmentHistory>> HistoryAsync(long tripId, CancellationToken token);
}
