namespace Logistics.Domain.Entities;

public sealed class StaffProfile
{
    public long AccountId { get; set; }
    public string StaffCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Department { get; set; }
    public string? JobTitle { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class StaffNotificationRead
{
    public long AccountId { get; set; }
    public string NotificationKey { get; set; } = "";
    public DateTimeOffset ReadAt { get; set; }
}
