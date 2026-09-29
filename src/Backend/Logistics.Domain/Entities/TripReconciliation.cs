using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class TripReconciliation
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public TripReconciliationStatus Status { get; set; } = TripReconciliationStatus.Pending;
    public int SuccessfulStopCount { get; set; }
    public int FailedStopCount { get; set; }
    public int ReturnedCargoCount { get; set; }
    public decimal? ApprovedDistanceKm { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Trip Trip { get; set; } = null!;
}
