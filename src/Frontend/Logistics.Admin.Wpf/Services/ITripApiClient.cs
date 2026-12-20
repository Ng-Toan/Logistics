using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Services;

public interface ITripApiClient
{
    Task<IReadOnlyList<RedeliveryRecord>> RedeliveryRecordsAsync(CancellationToken token=default)=>Task.FromResult<IReadOnlyList<RedeliveryRecord>>([]);
    Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
    Task<TripFailureCheck> FailAsync(long id,FailTripCommand input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<TripCompletionCheck> CompletionAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
    Task<TripCompletionCheck> CompleteAsync(long id,ExecutionCommand input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<IReadOnlyList<WarehouseSource>> WarehouseSourcesAsync(CancellationToken token=default)=>throw new NotSupportedException();
    Task<RedeliverySaved> GetRequestForRedeliveryAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
    Task<RedeliverySaved> CreateRedeliveryAsync(CreateRedelivery input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<RedeliverySaved> ReadyRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<RedeliverySaved> CancelRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<RedeliverySaved> ResizeRedeliveryAsync(long id,ResizeRedelivery input,CancellationToken token=default)=>throw new NotSupportedException();
    Task MeasureSourceAsync(long id,WarehouseWeightMeasurement input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default);
    Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default);
    Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default);
    Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default);
    Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default);
    Task<TripDetailResponse> CancelFrameworkAsync(long id, CancelFrameworkTripRequest input, CancellationToken token = default)
        => throw new NotSupportedException();
    Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default);
    Task<PlanningResult> PlanningPreviewAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<TripPlanningReadResponse> PlanningAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<PlanningResult> ApplyPlanningAsync(long id, ApplyTripPlanInput input, CancellationToken token = default) => throw new NotSupportedException();
    Task<AssignedReplanPreview> PreviewAssignedPlanAsync(long id, PlanningInput input, CancellationToken token = default) => throw new NotSupportedException();
    Task<PlanningResult> ReplanAssignedAsync(long id, AssignedReplanInput input, CancellationToken token = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<IReadOnlyList<TripAssignmentHistory>> AssignmentHistoryAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task AssignAsync(long id, long driverId, long rowVersion, string basis, CancellationToken token = default) => throw new NotSupportedException();
    Task AssignAsync(long id, long driverId, long rowVersion, string basis, string chainBasis, CancellationToken token = default)
        => AssignAsync(id,driverId,rowVersion,basis,token);
    Task<ExecutionProgress> ExecutionAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
    Task<ExecutionProgress> AdminHandoverAsync(long id,bool prepare,AdminHandoverInput input,CancellationToken token=default)=>throw new NotSupportedException();
    Task<ExecutionFile> AdminHandoverEvidenceAsync(long id,string name,string mime,byte[] bytes,CancellationToken token=default)=>throw new NotSupportedException();
    Task<ExecutionProgress> ConfirmHandoverAsync(long id, HandoverInput input, CancellationToken token = default) => throw new NotSupportedException();
    Task<byte[]> ExecutionEvidenceAsync(long id, long file, CancellationToken token = default) => throw new NotSupportedException();
    Task<Logistics.Contracts.Realtime.TripRealtimeSnapshot> ExecutionGpsAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
}
