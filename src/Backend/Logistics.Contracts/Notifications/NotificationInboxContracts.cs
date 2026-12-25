namespace Logistics.Contracts.Notifications;

public static class NotificationInboxTypes
{
    public const string All = "All";
    public const string Incident = "Incident";
    public const string Trip = "Trip";
    public const string Assignment = "Assignment";
    public const string Payment = "Payment";
    public const string Schedule = "Schedule";
    public const string System = "System";
    public const string Account = "Account";

    public static IReadOnlyList<string> Values { get; } =
    [
        All,
        Incident,
        Trip,
        Assignment,
        Payment,
        Schedule,
        System,
        Account
    ];
}

public sealed record NotificationInboxQuery
{
    public string? Type { get; init; }
    public bool UnreadOnly { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public sealed record NotificationInboxItem(
    long Id,
    string NotificationType,
    string Title,
    string Message,
    string? RelatedEntityType,
    long? RelatedEntityId,
    bool IsRead,
    DateTimeOffset? ReadAt,
    DateTimeOffset CreatedAt);

public sealed record NotificationInboxResponse(
    DateTimeOffset GeneratedAt,
    int UnreadCount,
    int Page,
    int PageSize,
    int Total,
    string Type,
    bool UnreadOnly,
    string Search,
    IReadOnlyList<NotificationInboxItem> Items);

public sealed record NotificationUnreadCountResponse(
    int UnreadCount,
    DateTimeOffset GeneratedAt);

public sealed record NotificationMarkReadResponse(
    long NotificationId,
    bool IsRead,
    DateTimeOffset? ReadAt,
    int UnreadCount);

public sealed record NotificationMarkAllReadResponse(
    int MarkedCount,
    int UnreadCount);
