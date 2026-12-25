using Logistics.Contracts.Notifications;

namespace Logistics.Application.Notifications;

public interface INotificationInboxService
{
    Task<NotificationInboxResponse> ReadInboxAsync(
        long accountId,
        NotificationInboxQuery query,
        CancellationToken ct = default);

    Task<NotificationUnreadCountResponse> GetUnreadCountAsync(
        long accountId,
        CancellationToken ct = default);

    Task<NotificationMarkReadResponse> MarkReadAsync(
        long accountId,
        long notificationId,
        CancellationToken ct = default);

    Task<NotificationMarkAllReadResponse> MarkAllReadAsync(
        long accountId,
        CancellationToken ct = default);
}
