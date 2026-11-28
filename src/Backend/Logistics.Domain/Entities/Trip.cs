using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Trip
{
    public long Id { get; set; }
    public long? CreatedByAccountId { get; set; }
    public string TripCode { get; set; } = string.Empty;
    public long RequestId { get; set; }
    public long? CurrentDriverId { get; set; }
    public TripStatus Status { get; set; } = TripStatus.WaitingAssignment;
    public DateTimeOffset PlannedStartAt { get; set; }
    public DateTimeOffset? PlannedEndAt { get; set; }
    public DateTimeOffset? ExecutionStartAt { get; set; }
    public DateTimeOffset? ExecutionCompletionAt { get; set; }
    public DateTimeOffset? OccupiedUntil { get; set; }
    public string? PlanningBasis { get; set; }
    public string? PlanningSnapshot { get; set; }
    public int? PlanningPolicyVersion { get; set; }
    public long? DepotReturnDriverId { get; set; }
    public DateTimeOffset? DepotReturnStartedAt { get; set; }
    public DateTimeOffset? DepotReturnEstimatedAt { get; set; }
    public DateTimeOffset? DepotReturnedAt { get; set; }
    public decimal? DepotLatitude { get; set; }
    public decimal? DepotLongitude { get; set; }
    public string? DepotLocationSource { get; set; }
    public double? DepotReturnRouteSeconds { get; set; }
    public DateTimeOffset? ActualStartAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? CustomerCompletedAt { get; set; }
    public DateTimeOffset? WorkCompletedAt { get; set; }
    public decimal? WorkEndLatitude { get; set; }
    public decimal? WorkEndLongitude { get; set; }
    public string? WorkEndAddress { get; set; }
    public string? WorkEndSource { get; set; }
    public decimal? PlannedDistanceKm { get; set; }
    public decimal? ActualDistanceKm { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public TransportRequest Request { get; set; } = null!;
    public Driver? CurrentDriver { get; set; }
}
