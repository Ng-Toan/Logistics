namespace Logistics.Domain.Entities;

public sealed class SystemSettings
{
    public int Id { get; set; } = 1;
    public string Payload { get; set; } = "{}";
    public long Version { get; set; } = 1;
    public DateTimeOffset? UpdatedAt { get; set; }
}
