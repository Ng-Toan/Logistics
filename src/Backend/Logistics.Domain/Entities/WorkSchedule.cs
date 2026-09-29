using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class WorkSchedule
{
    public long Id { get; set; }
    public string ScheduleCode { get; set; } = string.Empty;
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public WorkScheduleStatus Status { get; set; } = WorkScheduleStatus.Draft;
    public DateTimeOffset? PublishedAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

}
