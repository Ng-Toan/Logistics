namespace Logistics.Domain.Entities;

public class RoutePlanStop
{
    public long Id { get; set; }
    public long RoutePlanId { get; set; }
    public long TripStopId { get; set; }
    public int SequenceNumber { get; set; }
    public DateTimeOffset? EstimatedArrivalAt { get; set; }
    public decimal? DistanceFromPreviousKm { get; set; }
    public int? DurationFromPreviousMinutes { get; set; }

    public RoutePlan RoutePlan { get; set; } = null!;
    public TripStop TripStop { get; set; } = null!;
}
