using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Contracts.Notifications;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Notifications;

public sealed class NotificationInboxService(
    LogisticsDbContext db,
    TimeProvider clock) : INotificationInboxService
{
    public async Task<NotificationInboxResponse> ReadInboxAsync(
        long accountId,
        NotificationInboxQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await RequireEligibleAccountAsync(accountId, ct);

        var normalizedType = NormalizeFilterType(query.Type);
        var search = query.Search?.Trim() ?? string.Empty;

        if (query.Page is < 1 or > 10000
            || query.PageSize is < 1 or > 50
            || search.Length > 100)
        {
            throw new BadRequestException(
                "Bộ lọc hộp thư không hợp lệ. Trang từ 1 đến 10000, tối đa 50 dòng/trang; từ khóa tối đa 100 ký tự.");
        }

        var now = clock.GetUtcNow();

        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        if (transaction is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        }

        var accountNotifications = db.Notifications
            .AsNoTracking()
            .Where(n => n.AccountId == accountId);

        var unreadCount = await accountNotifications.CountAsync(n => !n.IsRead, ct);

        var filtered = accountNotifications;
        if (!string.Equals(normalizedType, NotificationInboxTypes.All, StringComparison.Ordinal))
        {
            var enumType = Enum.Parse<NotificationType>(normalizedType, ignoreCase: false);
            filtered = filtered.Where(n => n.NotificationType == enumType);
        }

        if (query.UnreadOnly)
        {
            filtered = filtered.Where(n => !n.IsRead);
        }

        if (search.Length > 0)
        {
            var lower = search.ToLowerInvariant();
            filtered = filtered.Where(n =>
                n.Title.ToLower().Contains(lower)
                || n.Message.ToLower().Contains(lower));
        }

        var total = await filtered.CountAsync(ct);
        var totalPages = Math.Max(1, (total + query.PageSize - 1) / query.PageSize);
        var page = Math.Min(query.Page, totalPages);
        var offset = (page - 1) * query.PageSize;

        var rows = await filtered
            .OrderByDescending(n => n.CreatedAt)
            .ThenByDescending(n => n.Id)
            .Skip(offset)
            .Take(query.PageSize)
            .Select(n => new NotificationInboxItem(
                n.Id,
                n.NotificationType.ToString(),
                n.Title,
                n.Message,
                n.RelatedEntityType,
                n.RelatedEntityId,
                n.IsRead,
                n.ReadAt,
                n.CreatedAt))
            .ToArrayAsync(ct);

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }

        return new NotificationInboxResponse(
            now,
            unreadCount,
            page,
            query.PageSize,
            total,
            normalizedType,
            query.UnreadOnly,
            search,
            rows);
    }

    public async Task<NotificationUnreadCountResponse> GetUnreadCountAsync(
        long accountId,
        CancellationToken ct = default)
    {
        await RequireEligibleAccountAsync(accountId, ct);
        var unreadCount = await db.Notifications
            .AsNoTracking()
            .CountAsync(n => n.AccountId == accountId && !n.IsRead, ct);

        return new NotificationUnreadCountResponse(unreadCount, clock.GetUtcNow());
    }

    public async Task<NotificationMarkReadResponse> MarkReadAsync(
        long accountId,
        long notificationId,
        CancellationToken ct = default)
    {
        await RequireEligibleAccountAsync(accountId, ct);
        if (notificationId <= 0)
        {
            throw new BadRequestException("Mã thông báo không hợp lệ.");
        }

        var now = clock.GetUtcNow();

        if (db.Database.IsRelational())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Atomic conditional update preserves the first ReadAt under concurrent callers.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.notifications
                SET is_read = true,
                    read_at = GREATEST({now}, created_at),
                    updated_at = GREATEST({now}, created_at)
                WHERE notification_id = {notificationId}
                  AND account_id = {accountId}
                  AND NOT is_read
                """, ct);

            var row = await db.Notifications
                .AsNoTracking()
                .Where(n => n.Id == notificationId && n.AccountId == accountId)
                .Select(n => new { n.Id, n.IsRead, n.ReadAt })
                .SingleOrDefaultAsync(ct)
                ?? throw new NotFoundException("Không tìm thấy thông báo.");

            var remaining = await db.Notifications
                .AsNoTracking()
                .CountAsync(n => n.AccountId == accountId && !n.IsRead, ct);

            await transaction.CommitAsync(ct);
            return new NotificationMarkReadResponse(row.Id, row.IsRead, row.ReadAt, remaining);
        }

        var entity = await db.Notifications
            .SingleOrDefaultAsync(n => n.Id == notificationId && n.AccountId == accountId, ct)
            ?? throw new NotFoundException("Không tìm thấy thông báo.");

        if (!entity.IsRead)
        {
            var readAt = now >= entity.CreatedAt ? now : entity.CreatedAt;
            entity.IsRead = true;
            entity.ReadAt = readAt;
            entity.UpdatedAt = readAt;
            await db.SaveChangesAsync(ct);
        }

        var unreadRemaining = await db.Notifications
            .AsNoTracking()
            .CountAsync(n => n.AccountId == accountId && !n.IsRead, ct);

        return new NotificationMarkReadResponse(entity.Id, entity.IsRead, entity.ReadAt, unreadRemaining);
    }

    public async Task<NotificationMarkAllReadResponse> MarkAllReadAsync(
        long accountId,
        CancellationToken ct = default)
    {
        await RequireEligibleAccountAsync(accountId, ct);
        var now = clock.GetUtcNow();

        if (db.Database.IsRelational())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var marked = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.notifications
                SET is_read = true,
                    read_at = GREATEST({now}, created_at),
                    updated_at = GREATEST({now}, created_at)
                WHERE account_id = {accountId}
                  AND NOT is_read
                """, ct);

            // Report the actual point-in-time remaining unread count (never hardcode 0).
            var remaining = await db.Notifications
                .AsNoTracking()
                .CountAsync(n => n.AccountId == accountId && !n.IsRead, ct);

            await transaction.CommitAsync(ct);
            return new NotificationMarkAllReadResponse(marked, remaining);
        }

        var unreadRows = await db.Notifications
            .Where(n => n.AccountId == accountId && !n.IsRead)
            .ToListAsync(ct);

        foreach (var row in unreadRows)
        {
            var readAt = now >= row.CreatedAt ? now : row.CreatedAt;
            row.IsRead = true;
            row.ReadAt = readAt;
            row.UpdatedAt = readAt;
        }

        if (unreadRows.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        var unreadRemaining = await db.Notifications
            .AsNoTracking()
            .CountAsync(n => n.AccountId == accountId && !n.IsRead, ct);

        return new NotificationMarkAllReadResponse(unreadRows.Count, unreadRemaining);
    }

    private async Task RequireEligibleAccountAsync(long accountId, CancellationToken ct)
    {
        var eligible = accountId > 0 && await db.Accounts
            .AsNoTracking()
            .AnyAsync(a =>
                a.Id == accountId
                && a.Status == AccountStatus.Active
                && !a.MustChangePassword
                && (a.Role == AccountRole.Admin || a.Role == AccountRole.Driver), ct);

        if (!eligible)
        {
            throw new ForbiddenException("Tài khoản không có quyền truy cập hộp thư thông báo này.");
        }
    }

    private static string NormalizeFilterType(string? rawType)
    {
        var candidate = string.IsNullOrWhiteSpace(rawType)
            ? NotificationInboxTypes.All
            : rawType.Trim();

        var match = NotificationInboxTypes.Values.FirstOrDefault(v =>
            string.Equals(v, candidate, StringComparison.OrdinalIgnoreCase));

        return match ?? throw new BadRequestException("Loại thông báo không hợp lệ.");
    }
}
