namespace Logistics.Contracts.Trips;

public sealed record ExecutionCommand(long RowVersion, Guid CommandId);
public sealed record CargoActual(long CargoLotId, decimal Quantity, decimal WeightKg, string? Reason);
public sealed record StopResultInput(long RowVersion, Guid CommandId, IReadOnlyList<CargoActual> Items, bool NoCargo = false);
public sealed record HandoverInput(long RowVersion, Guid CommandId, IReadOnlyList<CargoActual> Items);
public sealed record AdminHandoverInput(long RowVersion,Guid CommandId,IReadOnlyList<CargoActual> Items,string Reason);
public sealed record ExecutionFile(long Id, string Name, string ContentType, long Size, string Hash);
public sealed record ExecutionCargo(long Id, string Code, string Name, string Unit, decimal ExpectedQuantity,
    decimal ExpectedWeightKg, decimal CollectedQuantity, decimal CollectedWeightKg, decimal DeliveredQuantity,
    decimal DeliveredWeightKg, decimal? ActualQuantity, decimal? ActualWeightKg, string? Reason);
public sealed record ExecutionStop(long Id, string Kind, string Status, string Address, string ContactName,
    string ContactPhone, decimal Latitude, decimal Longitude, DateTimeOffset? ArrivedAt,
    DateTimeOffset? ServiceStartedAt, DateTimeOffset? CompletedAt, bool SkippedNoCargo,
    IReadOnlyList<ExecutionCargo> Cargo, IReadOnlyList<ExecutionFile> Evidence);
public sealed record ExecutionHandover(long Id, string Status, string Address, decimal? Latitude,
    decimal? Longitude, DateTimeOffset? ArrivedAt, DateTimeOffset? HandedOverAt, DateTimeOffset? ConfirmedAt,
    IReadOnlyList<CargoActual> Items, IReadOnlyList<ExecutionFile> Evidence, bool IsLegacy = false)
{
    public string RecordedSource { get; init; }="DRIVER";
    public long? RecordedByAccountId { get; init; }
    public string? RecordedByName { get; init; }
    public string? RecordedReason { get; init; }
    public DateTimeOffset? RecordedAt { get; init; }
}
public sealed record ExecutionProgress(long TripId, string TripCode, string Customer, string Status, long RowVersion,
    DateTimeOffset? PlannedStartAt, DateTimeOffset? PlannedCompletionAt, DateTimeOffset? DepartedAt,
    DateTimeOffset? CustomerCompletedAt, DateTimeOffset? WorkCompletedAt, IReadOnlyList<ExecutionStop> Stops,
    ExecutionHandover? Handover, string CompanyAddress, decimal? CompanyLatitude, decimal? CompanyLongitude,
    string? LocationSource, bool CanStart, bool CanWrite, DateTimeOffset? LastGpsAt,
    ExecutionDepotReturn? DepotReturn = null, ExecutionNextConnection? NextConnection = null,string DeliveryOutcome = "Unknown")
{ public bool CanHandover { get; init; } public string? PerformedDriverName { get; init; } public long? FailureIncidentId { get; init; } }
public sealed record ExecutionNextConnection(long TripId, string TripCode, string Mode, DateTimeOffset? StartAt, string? Issue,
    long AssignmentId = 0, string? PickupAddress = null);
public sealed record ExecutionDepotReturn(string Address, DateTimeOffset? StartedAt, DateTimeOffset? EstimatedAt,
    DateTimeOffset? ReturnedAt, bool CanStart, bool CanConfirm, string? UnavailableReason,
    decimal? Latitude = null, decimal? Longitude = null);
public sealed record ExecutionLimits(int MaxFiles = 10, long MaxFileBytes = 5_000_000, long MaxTotalBytes = 10_000_000);
public sealed record GpsJourney(bool Enabled, bool CanSend, string? BlockedReason, string? Basis = null,
    GpsJourneySegment? Segment = null)
{
    public int UpdateIntervalSeconds { get; init; } = 30;
    public int ProximityMeters { get; init; } = 100;
}
public sealed record GpsJourneyPoint(decimal Latitude, decimal Longitude);
public sealed record GpsJourneySegment(string Key, string Kind, string From, string To, double DurationSeconds,
    double DistanceMeters, string RouteBasis, bool AtDestination, IReadOnlyList<GpsJourneyPoint> Geometry,
    string? RouteFingerprint = null);

public sealed record DriverTripHistoryQuery(
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    string? Status = null,
    int Page = 1,
    int PageSize = 20);

public sealed record DriverTripHistoryItem(
    long TripId,
    string TripCode,
    string Customer,
    string Status,
    string DeliveryOutcome,
    DateTimeOffset? PlannedStartAt,
    DateTimeOffset? PlannedCompletionAt,
    DateTimeOffset? ActualStartAt,
    DateTimeOffset? WorkCompletedAt,
    int CompletedStopCount,
    int TotalStopCount,
    string? FirstPickupAddress,
    string? LastDeliveryAddress,
    int EvidenceCount);

public sealed record DriverTripHistoryPage(
    IReadOnlyList<DriverTripHistoryItem> Items,
    int Total,
    int Page,
    int PageSize,
    DateOnly EffectiveFromDate,
    DateOnly EffectiveToDate,
    string EffectiveStatus);
