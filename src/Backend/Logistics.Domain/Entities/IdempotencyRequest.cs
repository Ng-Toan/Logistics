using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class IdempotencyRequest
{
    public long Id { get; set; }
    public long? AccountId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public IdempotencyHttpMethod HttpMethod { get; set; }
    public string RequestPath { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public IdempotencyProcessingStatus ProcessingStatus { get; set; } = IdempotencyProcessingStatus.Processing;
    public int? ResponseStatusCode { get; set; }
    public JsonDocument? ResponseBody { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Account? Account { get; set; }
}
