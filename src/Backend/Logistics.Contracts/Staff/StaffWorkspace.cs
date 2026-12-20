using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Staff;

public sealed record StaffWorkspaceItem(string Key, string Kind, long Id, string Code,
    string Title, string? Reason, DateTimeOffset OccurredAt, bool CanEdit = false, bool IsRead = false);
public sealed record StaffDashboardResponse(int Returned, int PendingReview, int Drafts, int InTransit,
    IReadOnlyList<StaffWorkspaceItem> ActionItems, IReadOnlyList<StaffWorkspaceItem> Recent);
public sealed record StaffNotificationResponse(int UnreadCount, IReadOnlyList<StaffWorkspaceItem> Items);
public sealed record StaffNotificationReadRequest([StringLength(200)] string? Key = null, bool All = false);
public sealed record StaffProfileResponse(string Username, string? StaffCode, string? FullName,
    string? Phone, string? Email, string? Department, string? JobTitle);
