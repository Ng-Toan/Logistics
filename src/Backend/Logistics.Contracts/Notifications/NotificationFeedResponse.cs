namespace Logistics.Contracts.Notifications;

public static class NotificationKinds
{
    public const string All = "All", Assignment = "Assignment", WaitingAssignment = "WaitingAssignment",
        OverdueDelivery = "OverdueDelivery", StaleGps = "StaleGps", MissingGps = "MissingGps";
    public static IReadOnlyList<string> Values { get; } = [All, Assignment, WaitingAssignment, OverdueDelivery, StaleGps, MissingGps];
}

public sealed record NotificationFeedQuery
{
    public string? Kind { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

// A read projection of current alerts and assignment records, not a persisted inbox/read receipt.
public sealed record NotificationFeedResponse(DateTimeOffset GeneratedAt, int Page, int PageSize, int Total,
    string Kind, string Search, IReadOnlyList<NotificationFeedItem> Items);
public sealed record NotificationFeedItem(string Id, string Kind, long TripId, string TripCode,
    string? DriverName, string Title, string Message, DateTimeOffset BasisAt, bool IsSimulated = false);
