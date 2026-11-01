namespace Logistics.Contracts.Trips;

public sealed record CreateTripRequest(long RequestId, DateTimeOffset PlannedStartAt,
    DateTimeOffset PlannedEndAt, bool ConfirmedCustomerContact = false,
    string? CustomerContactNote = null);

public sealed record UpdateTripTimeRequest(DateTimeOffset PlannedStartAt,
    DateTimeOffset PlannedEndAt, long RowVersion);

public sealed record EligibleTripRequestResponse(long Id, string RequestCode,
    string CustomerName, DateTimeOffset? RequestedPickupAt,
    DateTimeOffset? RequestedDeliveryAt, decimal TotalWeightKg,
    decimal TotalVolumeM3);

public sealed record TripSummaryResponse(long Id, string TripCode, long RequestId,
    string RequestCode, string CustomerName, string Status,
    DateTimeOffset PlannedStartAt, DateTimeOffset PlannedEndAt,
    long RowVersion, int PickupCount, int DeliveryCount);

public sealed record TripStopResponse(long Id, long RequestStopId, string StopType,
    int SequenceNumber, string Address, string ContactName,
    string ContactPhone, DateTimeOffset? WindowStartAt,
    DateTimeOffset? WindowEndAt, string? Note);

public sealed record TripCargoResponse(long Id, string CargoCode, string CargoName,
    decimal Quantity, string Unit, decimal WeightKg, decimal? VolumeM3,
    long PickupStopId, long DeliveryStopId);

public sealed record TripDetailResponse(TripSummaryResponse Trip,
    DateTimeOffset? RequestedPickupAt, DateTimeOffset? RequestedDeliveryAt,
    string? ContractNumber, string? ContractStatus, string? DepositStatus,
    IReadOnlyList<TripStopResponse> Stops, IReadOnlyList<TripCargoResponse> CargoLots);

public sealed record TripCreatePreviewResponse(long RequestId, string RequestCode,
    string CustomerName, DateTimeOffset? RequestedPickupAt,
    DateTimeOffset? RequestedDeliveryAt, string? ContractNumber,
    string? ContractStatus, string? DepositStatus, decimal TotalWeightKg,
    decimal TotalVolumeM3, IReadOnlyList<TripStopResponse> Stops,
    IReadOnlyList<TripCargoResponse> CargoLots);
