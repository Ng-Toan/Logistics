using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class TripStop
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long RequestStopId { get; set; }
    public StopType StopType { get; set; }
    public TripStopStatus Status { get; set; } = TripStopStatus.Pending;
    public int PlannedSequence { get; set; }
    public int? ActualSequence { get; set; }
    public string Address { get; set; } = string.Empty;
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public DateTimeOffset? Eta { get; set; }
    public DateTimeOffset? ArrivedAt { get; set; }
    public DateTimeOffset? ServiceStartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FailureReason { get; set; }
    public bool SkippedNoCargo { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Trip Trip { get; set; } = null!;
    public RequestStop RequestStop { get; set; } = null!;
}
