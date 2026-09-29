using System.Text.Json;
using System.Net;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class AuditLog
{
    public long Id { get; set; }
    public long? ActorAccountId { get; set; }
    public AuditActorType ActorType { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public long? EntityId { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? CorrelationId { get; set; }
    public IPAddress? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public JsonDocument? Metadata { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Account? ActorAccount { get; set; }
}
