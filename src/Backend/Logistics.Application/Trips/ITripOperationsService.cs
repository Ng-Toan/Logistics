using Logistics.Contracts.Trips;
namespace Logistics.Application.Trips;
public interface ITripOperationsService
{
    Task<IReadOnlyList<RedeliveryRecord>> RecordsAsync(CancellationToken ct);
    Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken ct);
    Task<TripFailureCheck> FailAsync(long id,FailTripCommand input,long actor,CancellationToken ct);
    Task<TripCompletionCheck> CheckAsync(long id,CancellationToken ct);
    Task<TripCompletionCheck> CompleteAsync(long id,ExecutionCommand input,long actor,CancellationToken ct);
    Task<IReadOnlyList<WarehouseSource>> SourcesAsync(CancellationToken ct);
    Task<RedeliverySaved> ReadAsync(long id,CancellationToken ct);
    Task MeasureAsync(long item,WarehouseWeightMeasurement input,long actor,CancellationToken ct);
    Task<RedeliverySaved> CreateAsync(CreateRedelivery input,long actor,CancellationToken ct);
    Task<RedeliverySaved> ReadyAsync(long id,RedeliveryAction input,long actor,CancellationToken ct);
    Task<RedeliverySaved> ResizeAsync(long id,ResizeRedelivery input,long actor,CancellationToken ct);
    Task<RedeliverySaved> CancelAsync(long id,RedeliveryAction input,long actor,CancellationToken ct);
}
