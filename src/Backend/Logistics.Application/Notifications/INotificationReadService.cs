using Logistics.Contracts.Notifications;

namespace Logistics.Application.Notifications;

public interface INotificationReadService
{
    Task<NotificationFeedResponse> ReadAsync(NotificationFeedQuery query, CancellationToken ct = default);
}
