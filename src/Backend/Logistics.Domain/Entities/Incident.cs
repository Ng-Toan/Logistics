using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Incident
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long? TripStopId { get; set; }
    public long? ReportedByAccountId { get; set; }
    public long? RelatedDriverId { get; set; }
    public string? ContinuationStatus { get; set; }
    public string? InjuryStatus { get; set; }
    public Guid? CreationRequestId { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public DateTimeOffset? LocationRecordedAt { get; set; }
    public IncidentType IncidentType { get; set; }
    public IncidentSeverity Severity { get; set; }
    public IncidentStatus Status { get; set; } = IncidentStatus.Open;
    public string Description { get; set; } = string.Empty;
    public string? Resolution { get; set; }
    public DateTimeOffset ReportedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public long RowVersion { get; set; }

    public Trip Trip { get; set; } = null!;
    public TripStop? TripStop { get; set; }
    public Account? ReportedByAccount { get; set; }
}
