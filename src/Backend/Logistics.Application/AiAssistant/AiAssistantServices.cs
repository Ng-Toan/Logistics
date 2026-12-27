using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Application.AiAssistant;

public interface IAiAssistantService
{
    Task<AiCapability> CapabilityAsync(CancellationToken ct);
    Task<IReadOnlyList<AiConversationSummary>> ListAsync(long? requestId, CancellationToken ct);
    Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct);
    Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct);
    Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct);
    Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct);
    Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct);
    Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct);
    Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct);
}

public sealed class AiAssistantOptions
{
    public const string Section = "AiAssistant";
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "Gemini";
    public string Model { get; set; } = "gemini-3.5-flash-lite";
    public string ApiKey { get; set; } = "";
    public int MaxModelCalls { get; set; } = 6;
    public int MaxToolCalls { get; set; } = 12;
    public int TurnTimeoutSeconds { get; set; } = 120;
    public int MaxContextChars { get; set; } = 60000;
    public int MaxToolOutputChars { get; set; } = 24000;
    public int MaxOutputTokens { get; set; } = 4096;
    public int MaxConcurrentTurns { get; set; } = 4;
    public bool Ready => Enabled && Provider == "Gemini" && !string.IsNullOrWhiteSpace(ApiKey) &&
        System.Text.RegularExpressions.Regex.IsMatch(Model, "^[a-zA-Z0-9.-]{1,100}$") &&
        MaxModelCalls is >= 1 and <= 10 && MaxToolCalls is >= 1 and <= 20 &&
        TurnTimeoutSeconds is >= 10 and <= 180 && MaxContextChars is >= 10000 and <= 100000 &&
        MaxToolOutputChars is >= 1000 and <= 30000 && MaxOutputTokens is >= 256 and <= 8192 &&
        MaxConcurrentTurns is >= 1 and <= 16;
}

public sealed record AiToolDefinition(string Name, string Description, JsonElement Schema);
// Backend state used for tool availability, separate from optional provider diagnostics.
public sealed record AiToolContext(bool SelectedCustomer, bool PreparedProposal, bool HasProposal, bool ExistingRequest);
public sealed record AiModelReply(JsonObject Content, int? InputTokens, int? OutputTokens);
public sealed record AiInvocation(string Kind, string Name, string Outcome, long DurationMs, int? InputTokens = null, int? OutputTokens = null,
    long? RequestId = null, long? RequestVersion = null, Guid? TurnId = null, Guid? CallId = null, int? CallOrdinal = null,
    Guid? AttemptId = null, int? AttemptOrdinal = null, int? ToolOrdinal = null, DateTimeOffset? StartedAt = null,
    int? HttpStatus = null, string? Code = null, bool? WillRetry = null, double? RetryAfterSeconds = null, long? WaitMs = null,
    int? InputChars = null, int? OutputBytes = null, string? Fingerprint = null, string? SourceFingerprint = null,
    string? Source = null, Guid? ActionId = null, Guid? ParentTurnId = null, int? TotalTokens = null,
    int? ThoughtTokens = null, int? CachedTokens = null, double? BackoffSeconds = null, int? SkippedCount = null, AiToolArgumentIssue? ArgumentIssue = null, AiVerifiedDraftAction? DraftAction = null,
    AiProviderResponseDetails? ProviderResponse = null, int? RoutingCalls = null, int? MatrixCalls = null,
    AiVerifiedPlanAction? PlanAction = null);
public sealed record AiChatResult(string Answer, IReadOnlyList<AiInvocation> Invocations, string State = "Completed", string StopReason = "Completed");
public sealed record AiModelObservation(Guid TurnId, Guid CallId, int Ordinal, Func<AiInvocation, Task> Record,
    JsonElement? ResponseJsonSchema = null, string Stage = "Initial", AiModelContextState? Context = null);
public interface IAiModel
{
    Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct);
    Task<AiModelReply> GenerateObservedAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools,
        AiModelObservation observation, CancellationToken ct) => GenerateAsync(system, contents, tools, ct);
}
public interface IAiToolSession : IAsyncDisposable
{
    Task<IReadOnlyList<AiToolDefinition>> ListAsync(CancellationToken ct);
    Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken ct);
}
public interface IAiToolSessionFactory
{
    Task<IAiToolSession> OpenAsync(Func<CancellationToken, Task> authorize,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> handler, CancellationToken ct);
}
public sealed class AiAssistantException(string code) : Exception(code)
{
    public string Code { get; } = code;
    public int? HttpStatus { get; init; }
    public double? RetryAfterSeconds { get; init; }
}
