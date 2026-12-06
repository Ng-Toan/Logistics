namespace Logistics.Domain.Entities;

public sealed class AiConversation
{
    public Guid Id { get; set; }
    public long AdminId { get; set; }
    public long? RequestId { get; set; }
    public long? RequestVersion { get; set; }
    public long? SelectedCustomerId { get; set; }
    public string Workflow { get; set; } = "{}";
    public string? Plan { get; set; }
    public string Title { get; set; } = "";
    public long Version { get; set; } = 1;
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
public sealed class AiTurn
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public Guid ClientMessageId { get; set; }
    public int Sequence { get; set; }
    public string UserText { get; set; } = "";
    public string? Answer { get; set; }
    public string Status { get; set; } = "Processing";
    public string? ErrorCode { get; set; }
    public string? Action { get; set; }
    public string Invocations { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
}
public sealed class AiProposal
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public long Version { get; set; }
    public string Payload { get; set; } = "{}";
    public string Fingerprint { get; set; } = "";
    public string Validation { get; set; } = "{}";
    public string? Plan { get; set; }
    public string Status { get; set; } = "Prepared";
    public long? ConfirmedBy { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public long? CreatedRequestId { get; set; }
    public string? CreatedRequestCode { get; set; }
}
public sealed class AiDraftCommand
{
    public Guid Id { get; set; }
    public long AdminId { get; set; }
    public Guid ProposalId { get; set; }
    public long ProposalVersion { get; set; }
    public string Fingerprint { get; set; } = "";
    public long RequestId { get; set; }
    public string RequestCode { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
public sealed class AiConversationCard
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public Guid? TurnId { get; set; }
    public int AfterTurnSequence { get; set; }
    public int Position { get; set; }
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public Guid? ProposalId { get; set; }
    public long? ProposalVersion { get; set; }
    public string? Fingerprint { get; set; }
    public string Payload { get; set; } = "{}";
    public Guid? ActionKey { get; set; }
    public string? ActionHash { get; set; }
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
