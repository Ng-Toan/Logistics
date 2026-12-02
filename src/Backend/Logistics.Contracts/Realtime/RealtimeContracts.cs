namespace Logistics.Contracts.Realtime;

public sealed record DriverLocationRequest(
    long TripId,
    decimal Latitude,
    decimal Longitude,
    decimal? AccuracyMeters,
    bool IsSimulated,
    DateTimeOffset? CapturedAt = null,
    Guid? SampleId = null,
    string? JourneyBasis = null);

public sealed record DriverLocationUpdated(
    long LocationId,
    long TripId,
    long DriverId,
    decimal Latitude,
    decimal Longitude,
    decimal? AccuracyMeters,
    DateTimeOffset RecordedAt,
    bool IsSimulated,
    DateTimeOffset? ReceivedAt = null);

public sealed record TripStatusUpdated(
    long TripId,
    string Status,
    DateTimeOffset OccurredAt,
    bool IsDemo = false);

public sealed record DriverAssigned(
    long AssignmentId,
    long TripId,
    long DriverId,
    DateTimeOffset AssignedAt);


public sealed record TripRealtimeSnapshot(
    long TripId,
    string TripCode,
    string Status,
    DriverLocationUpdated? LastLocation,
    DateTimeOffset? WorkCompletedAt = null);
