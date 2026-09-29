using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class RoutePlan
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public int VersionNumber { get; set; }
    public RoutePlanStatus Status { get; set; } = RoutePlanStatus.Draft;
    public RouteProvider Provider { get; set; }
    public decimal TotalDistanceKm { get; set; }
    public int EstimatedDurationMinutes { get; set; }
    public string? RoutePolyline { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Trip Trip { get; set; } = null!;
}
