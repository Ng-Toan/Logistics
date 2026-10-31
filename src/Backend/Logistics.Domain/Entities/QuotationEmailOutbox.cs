namespace Logistics.Domain.Entities;

public sealed class QuotationEmailOutbox
{
    public long Id { get; set; }
    public long QuotationId { get; set; }
    public long TokenId { get; set; }
    public long EmailDeliveryLogId { get; set; }
    public long CommandId { get; set; }
    public string Kind { get; set; } = "INITIAL";
    public string State { get; set; } = "PENDING";
    public string ProtectedPayload { get; set; } = "";
    public short PayloadVersion { get; set; } = 1;
    public int AttemptCount { get; set; }
    public long ClaimGeneration { get; set; }
    public Guid? ClaimedBy { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ErrorCode { get; set; }
}

public sealed class QuotationEmailAttempt
{
    public long Id { get; set; }
    public long OutboxId { get; set; }
    public int AttemptNumber { get; set; }
    public Guid WorkerId { get; set; }
    public long ClaimGeneration { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string Outcome { get; set; } = "PROCESSING";
    public string? ErrorCode { get; set; }
}
