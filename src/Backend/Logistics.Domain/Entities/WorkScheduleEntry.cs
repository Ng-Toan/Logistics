using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class WorkScheduleEntry
{
    public long Id { get; set; }
    public long WorkScheduleId { get; set; }
    public long DriverId { get; set; }
    public ScheduleEntryType EntryType { get; set; }
    public ShiftType? ShiftType { get; set; }
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset EndAt { get; set; }
    public string? Note { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public WorkSchedule WorkSchedule { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
