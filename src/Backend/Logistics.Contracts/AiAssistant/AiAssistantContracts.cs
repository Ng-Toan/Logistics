using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;

namespace Logistics.Contracts.AiAssistant;

public sealed record AiCapability(bool Enabled, string Message);
public sealed record StartAiConversation(long? RequestId = null, long? RequestVersion = null);
public sealed record AiChatInput(Guid ClientMessageId, long Version, [Required, StringLength(8000, MinimumLength = 1)] string Text);
public sealed record AiEditProposal(long Version, CreateTransportRequestDraftRequest Payload);
public sealed record AiConfirmDraft(Guid CommandKey, Guid ProposalId, long Version, string Fingerprint, Guid? CardId = null);
public sealed record AiCardLocation(Guid ClientKey, string Address, decimal Latitude, decimal Longitude, string ConfirmationToken);
public sealed record AiCardAction(Guid CommandKey, string Action, long? CustomerId = null, AiCardLocation? Location = null);
public sealed record AiCardPayload(IReadOnlyList<AiCustomerOption>? Customers = null, AiProposalResponse? Proposal = null,
    Guid? StopKey = null, AiTimePlan? Plan = null, RequestStopInput? Stop = null, string Purpose = "Draft", bool? ResumeModel = null);
public sealed record AiCardResponse(Guid Id, int AfterTurnSequence, int Position, string Kind, string Status,
    Guid? ProposalId, long? ProposalVersion, string? Fingerprint, AiCardPayload Data, AiDraftResult? Result, DateTimeOffset CreatedAt,
    long? SelectedCustomerId = null);
// Omitted values retain the source time. Explicit JSON null is not a supported override.
public sealed record AiPlanPreviewInput(DateTimeOffset? StartAt = null, DateTimeOffset? DesiredDeliveryAt = null)
{
    public bool HasOverrides => StartAt.HasValue || DesiredDeliveryAt.HasValue;
}
public sealed record AiTimePlan(Guid Id, string Kind, string SourceType, long SourceVersion, string SourceFingerprint,
    DateTimeOffset? OriginalStartAt, DateTimeOffset? OriginalDesiredDeliveryAt, AiPlanPreviewInput Overrides,
    PlanningResult Baseline, PlanningResult Plan, double? CompletionDifferenceSeconds,
    double? OriginalDeliveryDifferenceSeconds, DateTimeOffset CalculatedAt, IReadOnlyList<string> UncheckedConditions,
    string? SourceRequestCode = null, long? SourceRequestId = null);
public sealed record AiConversationHistoryPage(IReadOnlyList<AiConversationSummary> Items, int? NextOffset);
public sealed record AiConversationSummary(Guid Id, long? RequestId, string Title, long Version, DateTimeOffset UpdatedAt);
public sealed record AiTurnResponse(Guid Id, Guid ClientMessageId, int Sequence, string UserText, string? Answer,
    string Status, string? ErrorCode, DateTimeOffset CreatedAt, string? Action = null, AiTurnDetails? Details = null, AiVerifiedDraftAction? DraftAction = null);
public sealed record AiAttemptDetails(Guid CallId, int CallOrdinal, Guid AttemptId, int AttemptOrdinal,
    DateTimeOffset? StartedAt, int? HttpStatus, string Outcome, string? Code, long DurationMs, double? RetryAfterSeconds,
    int? InputTokens = null, int? OutputTokens = null, int? TotalTokens = null, int? ThoughtTokens = null,
    int? CachedTokens = null, int? ResponseBytes = null, AiProviderResponseDetails? ProviderResponse = null);
public sealed record AiProviderResponseDetails(int MaxOutputTokens, string Category,
    int? CandidateCount = null, int? CandidateIndex = null, string? FinishReason = null,
    bool? HasFinishMessage = null, string? PromptBlockReason = null,
    int? PartCount = null, int? FunctionCallCount = null, int? ThoughtSignatureCount = null, string? ResponseMode = null);
public sealed record AiTurnDetails(Guid TurnId, string Source, Guid? ActionId, Guid? ParentTurnId, int ModelCalls,
    int HttpAttempts, int Retries, int ToolCalls, string StopReason, int? InputTokens, int? OutputTokens,
    double? RetryAfterSeconds, IReadOnlyList<AiAttemptDetails> Attempts, IReadOnlyList<AiToolDetails>? Tools = null, bool UsageComplete = false);
public sealed record AiToolArgumentIssue(string Path, string Expected, string Kind);
public sealed record AiToolDetails(string Name, int? Ordinal, string Outcome, string? Code, long DurationMs,
    AiToolArgumentIssue? ArgumentIssue = null);
public sealed record AiCustomerOption(long Id, string Code, string Name, string Type, bool Eligible);
public sealed record AiValidationIssue(string Field, string Kind, string Message);
public sealed record AiProposalValidation(bool CanCreateDraft, bool CanSubmit, IReadOnlyList<AiValidationIssue> Issues,
    IReadOnlyList<string> Warnings, AiCustomerOption? Customer);
public sealed record AiProposalResponse(Guid Id, long Version, string Fingerprint, CreateTransportRequestDraftRequest Payload,
    AiProposalValidation Validation, PlanningResult? Plan, string Status, long? RequestId, string? RequestCode,
    DateTimeOffset? ConfirmedAt, IReadOnlyList<AiTimePlan>? PlanScenarios = null);
public sealed record AiConversationResponse(Guid Id, long? RequestId, long? RequestVersion, string Title, long Version,
    bool IsProcessing, IReadOnlyList<AiTurnResponse> Turns, AiProposalResponse? Proposal, PlanningResult? Plan = null,
    IReadOnlyList<AiTimePlan>? PlanScenarios = null, IReadOnlyList<AiCardResponse>? Cards = null);
public sealed record AiVerifiedDraftAction(string State, Guid ProposalId, long Version, string Fingerprint, Guid CardId,
    AiDraftResult? Receipt = null)
{
    [JsonIgnore]
    public string Message => State switch
    {
        "AwaitingLocation" => "Bạn xác nhận vị trí tại các thẻ bản đồ. Đề xuất chưa tạo yêu cầu.",
        "AwaitingConfirmation" => "Bạn xem nội dung trên thẻ và xác nhận riêng nếu muốn tạo bản nháp.",
        "NeedsInformation" => "Bản xem trước còn thiếu dữ kiện. Bạn xem các mục cần bổ sung trên thẻ.",
        "Receipt" when Receipt is { RequestId: > 0 } result => $"Yêu cầu nháp {result.RequestCode} đã được Admin xác nhận trước đó.",
        _ => ""
    };
}
public sealed record AiDraftResult(long RequestId, string RequestCode, string Status);
