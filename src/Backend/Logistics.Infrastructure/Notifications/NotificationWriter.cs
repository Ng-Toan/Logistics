using Logistics.Application.Notifications;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Notifications;

public sealed class NotificationWriter(LogisticsDbContext db, TimeProvider clock) : INotificationWriter
{
    public const int MaxTitleLength = 200;
    public const int MaxRelatedEntityTypeLength = 50;

    public async Task AddForActiveAdminsAsync(
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default)
    {
        EnsureActiveTransactionIfRelational();
        var (cleanTitle, cleanMessage, cleanEntityType, cleanEntityId) =
            ValidatePayload(type, title, message, relatedEntityType, relatedEntityId);

        var adminIds = await db.Accounts
            .AsNoTracking()
            .Where(a =>
                a.Role == AccountRole.Admin
                && a.Status == AccountStatus.Active
                && !a.MustChangePassword)
            .OrderBy(a => a.Id)
            .Select(a => a.Id)
            .ToArrayAsync(ct);

        EnqueueForIds(adminIds, type, cleanTitle, cleanMessage, cleanEntityType, cleanEntityId);
    }

    public Task AddForAccountAsync(
        long accountId,
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default) =>
        AddForAccountsAsync([accountId], type, title, message, relatedEntityType, relatedEntityId, ct);

    public async Task AddForAccountsAsync(
        IReadOnlyCollection<long> accountIds,
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType = null,
        long? relatedEntityId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        EnsureActiveTransactionIfRelational();
        var (cleanTitle, cleanMessage, cleanEntityType, cleanEntityId) =
            ValidatePayload(type, title, message, relatedEntityType, relatedEntityId);

        var candidateIds = accountIds
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        if (candidateIds.Length == 0)
        {
            return;
        }

        // Retain notifications for existing accounts even if inactive/on-leave so valid
        // business transitions never roll back and drivers keep their operational history.
        var existingIds = await db.Accounts
            .AsNoTracking()
            .Where(a => candidateIds.Contains(a.Id))
            .OrderBy(a => a.Id)
            .Select(a => a.Id)
            .ToArrayAsync(ct);

        EnqueueForIds(existingIds, type, cleanTitle, cleanMessage, cleanEntityType, cleanEntityId);
    }

    private void EnqueueForIds(
        IReadOnlyList<long> recipientIds,
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType,
        long? relatedEntityId)
    {
        if (recipientIds.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();
        foreach (var accountId in recipientIds)
        {
            db.Notifications.Add(new Notification
            {
                AccountId = accountId,
                NotificationType = type,
                Title = title,
                Message = message,
                RelatedEntityType = relatedEntityType,
                RelatedEntityId = relatedEntityId,
                IsRead = false,
                ReadAt = null,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
    }

    private void EnsureActiveTransactionIfRelational()
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("NotificationWriter requires an active database transaction.");
        }
    }

    internal static (string Title, string Message, string? EntityType, long? EntityId) ValidatePayload(
        NotificationType type,
        string title,
        string message,
        string? relatedEntityType,
        long? relatedEntityId)
    {
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Loại thông báo không hợp lệ.");
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Tiêu đề thông báo không được để trống.", nameof(title));
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("Nội dung thông báo không được để trống.", nameof(message));
        }

        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length > MaxTitleLength)
        {
            trimmedTitle = trimmedTitle[..MaxTitleLength].TrimEnd();
        }

        var trimmedMessage = message.Trim();

        var hasType = !string.IsNullOrWhiteSpace(relatedEntityType);
        var hasId = relatedEntityId.HasValue;

        if (!hasType && !hasId)
        {
            if (relatedEntityType is not null)
            {
                throw new ArgumentException("Loại thực thể liên quan không được để trống khi được truyền vào.", nameof(relatedEntityType));
            }

            return (trimmedTitle, trimmedMessage, null, null);
        }

        if (!hasType || !hasId || relatedEntityId!.Value <= 0)
        {
            throw new ArgumentException(
                "Tham chiếu thực thể liên quan phải cung cấp đầy đủ cả loại và mã lớn hơn 0, hoặc đều là null.",
                nameof(relatedEntityType));
        }

        var trimmedEntityType = relatedEntityType!.Trim();
        if (trimmedEntityType.Length > MaxRelatedEntityTypeLength)
        {
            throw new ArgumentException(
                $"Loại thực thể liên quan tối đa {MaxRelatedEntityTypeLength} ký tự.",
                nameof(relatedEntityType));
        }

        return (trimmedTitle, trimmedMessage, trimmedEntityType, relatedEntityId.Value);
    }
}
