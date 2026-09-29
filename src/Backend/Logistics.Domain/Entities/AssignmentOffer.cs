using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class AssignmentOffer
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long DriverId { get; set; }
    public AssignmentOfferStatus Status { get; set; } = AssignmentOfferStatus.Pending;
    public DateTimeOffset OfferedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RespondedAt { get; set; }
    public string? RejectionReason { get; set; }
    public JsonDocument ScheduleSnapshot { get; set; } = null!;
    public long RowVersion { get; set; }

    public Trip Trip { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
