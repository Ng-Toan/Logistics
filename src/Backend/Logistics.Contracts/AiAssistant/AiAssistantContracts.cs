using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;

namespace Logistics.Contracts.AiAssistant;

public sealed record AiCapability(bool Enabled, string Message);
public sealed record StartAiConversation(long? RequestId = null, long? RequestVersion = null);
public sealed record AiChatInput(Guid ClientMessageId, long Version, [Required, StringLength(8000, MinimumLength = 1)] string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RetryOfTurnId = null);
public sealed record AiEditProposal(long Version, CreateTransportRequestDraftRequest Payload);
public sealed record AiConfirmDraft(Guid CommandKey, Guid ProposalId, long Version, string Fingerprint, Guid? CardId = null);
public sealed record AiCardLocation(Guid ClientKey, string Address, decimal Latitude, decimal Longitude, string ConfirmationToken);
public sealed record AiCardAction(Guid CommandKey, string Action, long? CustomerId = null, AiCardLocation? Location = null);
public sealed record AiCardPayload(IReadOnlyList<AiCustomerOption>? Customers = null, AiProposalResponse? Proposal = null,
    Guid? StopKey = null, AiTimePlan? Plan = null, RequestStopInput? Stop = null, string Purpose = "Draft", bool? ResumeModel = null);
public sealed record AiCardResponse(Guid Id, int AfterTurnSequence, int Position, string Kind, string Status,
    Guid? ProposalId, long? ProposalVersion, string? Fingerprint, AiCardPayload Data, AiDraftResult? Result, DateTimeOffset CreatedAt,
    long? SelectedCustomerId = null);
// Omitted values retain the referenced scenario's effective time, or the source time when no scenario is specified.
public sealed record AiPlanPreviewInput(DateTimeOffset? StartAt = null, DateTimeOffset? DesiredDeliveryAt = null,
    bool SuggestOrder = false, bool CheckDrivers = false, bool AreaOnly = false,
    Guid? ScenarioId = null, bool UseOriginal = false)
{
    public bool HasOverrides => StartAt.HasValue || DesiredDeliveryAt.HasValue;
}
public sealed record AiTimePlan(Guid Id, string Kind, string SourceType, long SourceVersion, string SourceFingerprint,
    DateTimeOffset? OriginalStartAt, DateTimeOffset? OriginalDesiredDeliveryAt, AiPlanPreviewInput Overrides,
    PlanningResult Baseline, PlanningResult Plan, double? CompletionDifferenceSeconds,
    double? OriginalDeliveryDifferenceSeconds, DateTimeOffset CalculatedAt, IReadOnlyList<string> UncheckedConditions,
    string? SourceRequestCode = null, long? SourceRequestId = null, AiPlanAssessment? Assessment = null)
{
    // Absent in archived cards: version 1 included volume. Never infer current eligibility from it.
    public int CapacityPolicyVersion { get; init; } = 1;
    [JsonIgnore]
    public bool IsCurrentPolicy => Plan.PolicyVersion == PlanningPolicy.CurrentVersion && CapacityPolicyVersion == PlanningPolicy.CapacityVersion &&
        (Assessment is null || Assessment.DriverOutcome == "NotChecked" || Assessment.DriverPolicyVersion == PlanningPolicy.DriverCandidateVersion);
}
public sealed record AiPlanPoint(long StopId, Guid? ClientKey, string Kind, string Address, bool LocationConfirmed,
    bool? InServiceArea, string? BoundaryVersion, string? AreaNote)
{
    [JsonIgnore]
    public AiPlanAreaStatus AreaStatus => !LocationConfirmed ? AiPlanAreaStatus.Unknown : InServiceArea switch
    {
        true => AiPlanAreaStatus.Inside,
        false => AiPlanAreaStatus.Outside,
        null => AiPlanAreaStatus.Unknown
    };
}
[JsonConverter(typeof(JsonStringEnumConverter<AiPlanAreaStatus>))]
public enum AiPlanAreaStatus { Inside, Outside, Unknown }

public sealed record AiPlanAreaException(long StopId, Guid? ClientKey, string Kind, AiPlanAreaStatus Status, bool LocationConfirmed);
public sealed record AiPlanAreaSummary(int Total, int Inside, int Outside, int Unknown, bool AllInside,
    IReadOnlyList<AiPlanAreaException> Exceptions, int PointsReturned, int PointsOmitted, string? DetailGuidance);
public sealed record AiPlanRoute(IReadOnlyList<long> OriginalOrder, IReadOnlyList<long> ProposedOrder,
    double OriginalMeters, double ProposedMeters, double OriginalSeconds, double ProposedSeconds, bool Improved, string Method,
    double DistanceDeltaMeters, double DurationDeltaSeconds);
public sealed record AiPlanDriver(string Code, string Name, string? Vehicle, string Outcome, IReadOnlyList<string> Reasons,
    PlanningResult? CandidatePlan = null, string? ChainBasis = null, decimal? WeightCapacityKg = null);
// VolumeM3 reads historical scenarios only; new assessments omit it and old policies are invalidated.
public sealed record AiPlanAssessment(IReadOnlyList<AiPlanPoint> Points, decimal? WeightKg, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? VolumeM3,
    AiPlanRoute? Route, string? RouteNote, string DriverOutcome, DateTimeOffset? DriversCheckedAt,
    IReadOnlyList<AiPlanDriver> Drivers, int RoutingCalls, int MatrixCalls, int DriverCount = 0, double? DistanceMeters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiPlanAreaSummary? AreaSummary = null)
{
    public int OutsideShiftCount { get; init; }
    public int ShiftCoveredCount { get; init; }
    // A calculated current route is not proof that an optimization comparison completed.
    public string OptimizationOutcome { get; init; } = "NotRequested";
    public Guid? ComparedScenarioId { get; init; }
    public int DriverPolicyVersion { get; init; } = 1;
    public AiPlanAreaSummary SummarizeArea(int pointsReturned)
    {
        if (AreaSummary is { } summary) return summary;
        var exceptions = Points.Where(point => point.AreaStatus != AiPlanAreaStatus.Inside)
            .Select(point => new AiPlanAreaException(point.StopId, point.ClientKey, point.Kind, point.AreaStatus, point.LocationConfirmed))
            .ToArray();
        var outside = exceptions.Count(point => point.Status == AiPlanAreaStatus.Outside);
        return new(Points.Count, Points.Count - exceptions.Length, outside, exceptions.Length - outside,
            Points.Count > 0 && exceptions.Length == 0, exceptions, pointsReturned, Points.Count - pointsReturned,
            pointsReturned < Points.Count ? "Mẫu points và địa chỉ có thể được rút gọn. Thẻ phương án hiển thị đầy đủ từng điểm và địa chỉ." : null);
    }
}
public sealed record AiConversationHistoryPage(IReadOnlyList<AiConversationSummary> Items, int? NextOffset);
public sealed record AiConversationSummary(Guid Id, long? RequestId, string Title, long Version, DateTimeOffset UpdatedAt);
public sealed record AiTurnResponse(Guid Id, Guid ClientMessageId, int Sequence, string UserText, string? Answer,
    string Status, string? ErrorCode, DateTimeOffset CreatedAt, string? Action = null, AiTurnDetails? Details = null, AiVerifiedDraftAction? DraftAction = null,
    AiVerifiedPlanAction? PlanAction = null);
public sealed record AiVerifiedPlanAction(string Task, Guid ScenarioId, Guid CardId, string SourceType, long SourceVersion);
public sealed record AiAttemptDetails(Guid CallId, int CallOrdinal, Guid AttemptId, int AttemptOrdinal,
    DateTimeOffset? StartedAt, int? HttpStatus, string Outcome, string? Code, long DurationMs, double? RetryAfterSeconds,
    int? InputTokens = null, int? OutputTokens = null, int? TotalTokens = null, int? ThoughtTokens = null,
    int? CachedTokens = null, int? ResponseBytes = null, AiProviderResponseDetails? ProviderResponse = null);
public sealed record AiProviderResponseDetails(int MaxOutputTokens, string Category,
    int? CandidateCount = null, int? CandidateIndex = null, string? FinishReason = null,
    bool? HasFinishMessage = null, string? PromptBlockReason = null,
    int? PartCount = null, int? FunctionCallCount = null, int? ThoughtSignatureCount = null, string? ResponseMode = null)
{
    public AiProviderRequestDetails? Request { get; init; }
    // Only a name from the server-declared tools; never the provider's raw message/arguments.
    public string? FinishMessageToolHint { get; init; }
}
public sealed record AiModelContextState(bool SelectedCustomer, bool PreparedProposal, bool ExistingRequest, bool DraftContinuation);
public sealed record AiProviderRequestDetails(string Version, string RuntimeBuild, string SchemaFingerprint, string Stage,
    IReadOnlyList<string> Tools, int MessageCount, int FunctionCalls, int FunctionResponses,
    int ResponsesWithoutCall, int CallsWithoutResponse, int ThoughtParts, int SignedParts, AiModelContextState? Context);
public sealed record AiTurnDetails(Guid TurnId, string Source, Guid? ActionId, Guid? ParentTurnId, int ModelCalls,
    int HttpAttempts, int Retries, int ToolCalls, string StopReason, int? InputTokens, int? OutputTokens,
    double? RetryAfterSeconds, IReadOnlyList<AiAttemptDetails> Attempts, IReadOnlyList<AiToolDetails>? Tools = null, bool UsageComplete = false,
    string? AnalysisTask = null, string? AnalysisSource = null, bool AnalysisRecoveryUsed = false);
public sealed record AiToolArgumentIssue(string Path, string Expected, string Kind);
public sealed record AiToolDetails(string Name, int? Ordinal, string Outcome, string? Code, long DurationMs,
    AiToolArgumentIssue? ArgumentIssue = null, int? RoutingCalls = null, int? MatrixCalls = null);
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
