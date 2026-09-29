using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CompanyCalendar
{
    public DateOnly CalendarDate { get; set; }
    public CompanyCalendarDayType DayType { get; set; }
    public string DayName { get; set; } = string.Empty;
    public bool IsWorkingDay { get; set; }
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public string? Note { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

}
