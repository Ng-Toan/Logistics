namespace Logistics.Domain.Entities;

public sealed class IncidentUpdate
{
    public long Id { get; set; }
    public long IncidentId { get; set; }
    public long AuthorAccountId { get; set; }
    public Guid RequestId { get; set; }
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
