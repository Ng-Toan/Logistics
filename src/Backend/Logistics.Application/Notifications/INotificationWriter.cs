using Logistics.Domain.Enums;

namespace Logistics.Application.Notifications;

public interface INotificationWriter
{
    Task AddForActiveAdminsAsync(
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default);

    Task AddForAccountAsync(
        long accountId,
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default);

    Task AddForAccountsAsync(
        IReadOnlyCollection<long> accountIds,
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default);
}
