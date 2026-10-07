namespace Logistics.Contracts.Realtime;

public sealed record DriverLocationRequest(
    long TripId,
    decimal Latitude,
    decimal Longitude,
    decimal? AccuracyMeters,
    bool IsSimulated);

public sealed record DriverLocationUpdated(
    long LocationId,
    long TripId,
    long DriverId,
    decimal Latitude,
    decimal Longitude,
    decimal? AccuracyMeters,
    DateTimeOffset RecordedAt,
    bool IsSimulated);

public sealed record TripStatusUpdated(
    long TripId,
    string Status,
    DateTimeOffset OccurredAt,
    bool IsDemo = false);

public sealed record NewAssignmentReceived(
    long OfferId,
    long TripId,
    long DriverId,
    DateTimeOffset ExpiresAt);

public sealed record AssignmentExpired(
    long OfferId,
    long TripId,
    long DriverId,
    DateTimeOffset ExpiredAt);

public sealed record TripRealtimeSnapshot(
    long TripId,
    string TripCode,
    string Status,
    DriverLocationUpdated? LastLocation);
