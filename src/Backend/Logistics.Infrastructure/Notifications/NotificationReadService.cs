using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Contracts.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Notifications;

public sealed class NotificationReadService(LogisticsDbContext db, TimeProvider clock, OperationalAlertReader alerts) : INotificationReadService
{
    public async Task<NotificationFeedResponse> ReadAsync(NotificationFeedQuery query, CancellationToken ct = default)
    {
        var kind = NotificationKinds.Values.FirstOrDefault(k => string.Equals(k, query.Kind?.Trim() ?? NotificationKinds.All, StringComparison.OrdinalIgnoreCase));
        var search = query.Search?.Trim() ?? "";
        if (kind == null || query.Page is < 1 or > 10000 || query.PageSize is < 1 or > 50 || search.Length > 100)
            throw new BadRequestException("Bộ lọc thông báo không hợp lệ. Trang từ 1 đến 10000, tối đa 50 dòng/trang; từ khóa tối đa 100 ký tự.");
        var now = clock.GetUtcNow();
        var date = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime);
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        if (transaction is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        }
        var current = kind == NotificationKinds.Assignment ? [] : (await alerts.ReadAsync(now, date, ct)).Items;
        var selected = current.Where(n => (kind == NotificationKinds.All || n.Kind == kind) &&
            (search.Length == 0 || n.TripCode.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                n.DriverName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        var assignments = db.TripAssignments.AsNoTracking().Where(a => a.Trip.Request.DeletedAt == null &&
            a.AssignedAt > DateTimeOffset.MinValue && a.AssignedAt <= now);
        if (kind is not (NotificationKinds.All or NotificationKinds.Assignment)) assignments = assignments.Where(_ => false);
        if (search.Length > 0)
        {
            var lower = search.ToLowerInvariant();
            assignments = assignments.Where(a => a.Trip.TripCode.ToLower().Contains(lower) || a.Driver.FullName.ToLower().Contains(lower));
        }
        var count = await assignments.CountAsync(ct);
        var total = checked(count + selected.Length);
        var page = Math.Min(query.Page, Math.Max(1, (total + query.PageSize - 1) / query.PageSize));
        var offset = (page - 1) * query.PageSize;
        // At most alertCount assignments can move past the requested offset when the two feeds merge.
        // Skip only assignment rows guaranteed to precede that offset; never materialize the whole history.
        var assignmentSkip = Math.Max(0, offset - selected.Length);
        var records = await assignments.OrderByDescending(a => a.AssignedAt).ThenByDescending(a => a.Id)
            .Skip(assignmentSkip).Take(query.PageSize + selected.Length)
            .Select(a => new { a.Id, a.TripId, a.Trip.TripCode, DriverName = a.Driver.FullName, a.AssignedAt }).ToListAsync(ct);
        var items = selected.Concat(records.Select(a => new NotificationFeedItem($"assignment:{a.Id:D20}", NotificationKinds.Assignment,
                a.TripId, a.TripCode, a.DriverName, "Đã phân công tài xế", $"{a.DriverName} được phân công cho chuyến {a.TripCode}.", a.AssignedAt)))
            .OrderByDescending(n => n.BasisAt).ThenByDescending(n => n.Id, StringComparer.Ordinal)
            .Skip(offset - assignmentSkip).Take(query.PageSize).ToArray();
        if (transaction != null) await transaction.CommitAsync(ct);
        return new(now, page, query.PageSize, total, kind, search, items);
    }
}
