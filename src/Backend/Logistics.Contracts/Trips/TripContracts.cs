namespace Logistics.Contracts.Trips;

// VolumeM3/TotalVolumeM3 remain in read contracts for historical compatibility only.
// Current clients must not use these archive values to assess capacity.

public sealed record CreateTripRequest(long RequestId, DateTimeOffset PlannedStartAt,
    DateTimeOffset PlannedEndAt, bool ConfirmedCustomerContact = false,
    string? CustomerContactNote = null);

public sealed record CancelFrameworkTripRequest(long RowVersion, long RequestVersion, string Reason);
public sealed record FrameworkCancellation(long RequestVersion, string AgreementNumber, string Status, decimal Amount);

public sealed record UpdateTripTimeRequest(DateTimeOffset PlannedStartAt,
    DateTimeOffset PlannedEndAt, long RowVersion);

public sealed record EligibleTripRequestResponse(long Id, string RequestCode,
    string CustomerName, DateTimeOffset? RequestedPickupAt,
    DateTimeOffset? RequestedDeliveryAt, decimal TotalWeightKg,
    decimal TotalVolumeM3);

public sealed record TripSummaryResponse(long Id, string TripCode, long RequestId,
    string RequestCode, string CustomerName, string Status,
    DateTimeOffset PlannedStartAt, DateTimeOffset PlannedEndAt,
    long RowVersion, int PickupCount, int DeliveryCount,
    DateTimeOffset? ExecutionStartAt = null, DateTimeOffset? ExecutionCompletionAt = null,
    DateTimeOffset? OccupiedUntil = null, long? CurrentDriverId = null, string? CurrentDriverName = null,
    string DeliveryOutcome="Unknown",string? PerformedDriverName=null,DateTimeOffset? WorkCompletedAt=null,bool HasAssignmentHistory=false);

public sealed record TripStopResponse(long Id, long RequestStopId, string StopType,
    int SequenceNumber, string Address, string ContactName,
    string ContactPhone, DateTimeOffset? WindowStartAt,
    DateTimeOffset? WindowEndAt, string? Note);

public sealed record TripCargoResponse(long Id, string CargoCode, string CargoName,
    decimal Quantity, string Unit, decimal WeightKg, decimal? VolumeM3,
    long PickupStopId, long DeliveryStopId);

public sealed record TripDetailResponse(TripSummaryResponse Trip,
    DateTimeOffset? RequestedPickupAt, DateTimeOffset? RequestedDeliveryAt,
    IReadOnlyList<TripStopResponse> Stops, IReadOnlyList<TripCargoResponse> CargoLots,
    bool CanEditPlannedTime = false)
{
    public FrameworkCancellation? CancellationOption { get; init; }
    public Logistics.Contracts.TransportRequests.RequestFulfillment? Fulfillment { get; init; }
}

public sealed record TripCreatePreviewResponse(long RequestId, string RequestCode,
    string CustomerName, DateTimeOffset? RequestedPickupAt,
    DateTimeOffset? RequestedDeliveryAt, decimal TotalWeightKg,
    decimal TotalVolumeM3, IReadOnlyList<TripStopResponse> Stops,
    IReadOnlyList<TripCargoResponse> CargoLots);
