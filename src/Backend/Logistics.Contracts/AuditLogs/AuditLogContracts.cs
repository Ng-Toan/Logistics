namespace Logistics.Contracts.AuditLogs;

public static class AuditLogQueryConstants
{
    public const int DefaultWindowDays = 30;
    public const int MaxWindowDays = 366;
    public const int MinPage = 1;
    public const int MaxPage = 10000;
    public const int MinPageSize = 1;
    public const int MaxPageSize = 50;
    public const int DefaultPageSize = 20;
    public const int MaxSearchLength = 100;
    public const int MaxActionLength = 100;
    public const int MaxEntityTypeLength = 50;
    public const int MaxFilterOptions = 200;
    public const int MaxMetadataDepth = 16;
    public const string RedactedValue = "[ĐÃ ẨN]";
    public const string RedactionFallback = "[Không thể hiển thị metadata an toàn]";

    public static readonly IReadOnlyList<string> AllowedActorTypes =
    [
        "ADMIN",
        "STAFF",
        "DRIVER",
        "SYSTEM",
        "CUSTOMER_EMAIL"
    ];
}

public sealed record AuditLogQuery(
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    string? ActorType = null,
    string? Action = null,
    string? EntityType = null,
    string? Search = null,
    int Page = 1,
    int PageSize = AuditLogQueryConstants.DefaultPageSize);

public sealed record AuditLogSummaryItem(
    long Id,
    DateTimeOffset CreatedAt,
    string ActorType,
    long? ActorAccountId,
    string? ActorUsername,
    string Action,
    string EntityType,
    long? EntityId,
    string Description,
    string? Reason,
    bool HasMetadata);

public sealed record AuditLogDetailResponse(
    long Id,
    DateTimeOffset CreatedAt,
    string ActorType,
    long? ActorAccountId,
    string? ActorUsername,
    string Action,
    string EntityType,
    long? EntityId,
    string Description,
    string? Reason,
    bool HasMetadata,
    string? CorrelationId,
    string? IpAddress,
    string? UserAgent,
    string? MetadataJson);

public sealed record AuditLogPageResponse(
    IReadOnlyList<AuditLogSummaryItem> Items,
    int Page,
    int PageSize,
    int Total,
    int TotalPages,
    DateOnly EffectiveFromDate,
    DateOnly EffectiveToDate,
    IReadOnlyList<string> AvailableActions,
    IReadOnlyList<string> AvailableEntityTypes);
