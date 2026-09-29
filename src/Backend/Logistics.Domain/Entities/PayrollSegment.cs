namespace Logistics.Domain.Entities;

public class PayrollSegment
{
    public long Id { get; set; }
    public long PayrollItemId { get; set; }
    public long TripAssignmentId { get; set; }
    public long TripId { get; set; }
    public decimal ApprovedDistanceKm { get; set; }
    public decimal RatePerKm { get; set; }
    public decimal Amount { get; set; }

    public PayrollItem PayrollItem { get; set; } = null!;
    public TripAssignment TripAssignment { get; set; } = null!;
    public Trip Trip { get; set; } = null!;
}
