namespace Logistics.Domain.Entities;

public sealed class ContractEmailJob
{
    public long Id { get; set; }
    public long ContractId { get; set; }
    public string ProtectedPayload { get; set; } = "";
    public string? ProtectedLink { get; set; }
    public string State { get; set; } = "PENDING";
    public int AttemptCount { get; set; }
    public int CycleAttempt { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    public Guid? WorkerId { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? FirstSentAt { get; set; }
    public string? ErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
public sealed class ContractEmailAttempt
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public int Number { get; set; }
    public Guid WorkerId { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? TransportSuccessAt { get; set; }
    public string Outcome { get; set; } = "PROCESSING";
    public string? ErrorCode { get; set; }
    public bool TransientFailure { get; set; }
}
