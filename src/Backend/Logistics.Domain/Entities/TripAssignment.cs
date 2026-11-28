namespace Logistics.Domain.Entities;

public class TripAssignment
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long DriverId { get; set; }
    public long? AssignmentOfferId { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset? UnassignedAt { get; set; }
    public string? UnassignmentReason { get; set; }
    public bool IsCurrent { get; set; } = true;
    public decimal? ApprovedDistanceKm { get; set; }
    public long? ConnectionSourceTripId { get; set; }
    public string? ConnectionMode { get; set; }
    public string? ChainBasis { get; set; }

    public Trip Trip { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
    public AssignmentOffer? AssignmentOffer { get; set; }
}
