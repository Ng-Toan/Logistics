using Logistics.Contracts.Trips;
namespace Logistics.Contracts.Realtime;

public sealed record SimulationCapability(bool Enabled);
public sealed record SimulationPosition(long LocationId, long TripId, long DriverId, decimal Latitude,
    decimal Longitude, decimal? AccuracyMeters, DateTimeOffset RecordedAt, DateTimeOffset ReceivedAt);
public sealed record SimulationDriver(long DriverId, string DriverCode, string Name, string? VehicleType,
    long? TripId, string? TripCode, string Context, string WorkState, string Description,
    SimulationPosition? Position, IReadOnlyList<long> AssignedTripIds, DateTimeOffset? ContextStartedAt = null);
public sealed record SimulationSnapshot(DateTimeOffset ReadAt, IReadOnlyList<SimulationDriver> Drivers);
public sealed record SimulationDetail(SimulationDriver Driver, string RequestCode, ExecutionProgress? Progress,
    GpsJourneySegment? Segment, string? RouteIssue);
