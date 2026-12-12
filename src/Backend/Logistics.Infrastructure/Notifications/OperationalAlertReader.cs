using Logistics.Contracts.Notifications;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Notifications;

public sealed record OperationalGps(long Id, decimal Latitude, decimal Longitude, DateTimeOffset RecordedAt, bool IsSimulated);
public sealed record OperatingLocation(long TripId, string TripCode, long? DriverId, string? DriverName,
    DateTimeOffset WorkStartedAt, OperationalGps? Position);
public sealed record OperationalAlerts(IReadOnlyList<NotificationFeedItem> Items, IReadOnlyList<OperatingLocation> Locations);

// Shared read rules keep Dashboard totals and the detailed notification feed consistent.
public sealed class OperationalAlertReader(LogisticsDbContext db)
{
    public const int GpsStaleSeconds = 90;
    public async Task<OperationalAlerts> ReadAsync(DateTimeOffset now, DateOnly date, CancellationToken ct)
    {
        var end = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var operating = db.Trips.AsNoTracking().Where(t => t.Request.DeletedAt == null && t.ActualStartAt != null &&
            t.WorkCompletedAt == null && (t.Status == TripStatus.InProgress || t.Status == TripStatus.Paused));
        var rows = await operating.Select(t => new
        {
            t.Id, t.TripCode, t.CurrentDriverId, DriverName = t.CurrentDriver == null ? null : t.CurrentDriver.FullName,
            StartedAt = t.ActualStartAt!.Value,
            Last = db.GpsLocations.Where(g => g.TripId == t.Id && g.DriverId == t.CurrentDriverId &&
                g.RecordedAt >= t.ActualStartAt && g.RecordedAt <= now &&
                g.Latitude >= -90 && g.Latitude <= 90 && g.Longitude >= -180 && g.Longitude <= 180)
                .OrderByDescending(g => g.RecordedAt).ThenByDescending(g => g.Id).FirstOrDefault()
        }).ToListAsync(ct);
        var locations = rows.Select(r => new OperatingLocation(r.Id, r.TripCode, r.CurrentDriverId, r.DriverName, r.StartedAt,
            r.Last == null ? null : new(r.Last.Id, r.Last.Latitude, r.Last.Longitude, r.Last.RecordedAt, r.Last.Source == GpsSource.Simulated))).ToArray();
        var waiting = await db.Trips.AsNoTracking().Where(t => t.Request.DeletedAt == null &&
            t.Status == TripStatus.WaitingAssignment && (t.ExecutionStartAt ?? t.PlannedStartAt) < end)
            .Select(t => new { t.Id, t.TripCode, Start = t.ExecutionStartAt ?? t.PlannedStartAt }).ToArrayAsync(ct);
        var overdue = await db.TripStops.AsNoTracking().Where(s => s.StopType == StopType.Delivery &&
            !s.SkippedNoCargo && s.Status != TripStopStatus.Completed && s.Status != TripStopStatus.Partial &&
            s.Status != TripStopStatus.Failed && s.RequestStop.WindowEndAt < now &&
            s.Trip.Request.DeletedAt == null && s.Trip.ActualStartAt != null && s.Trip.WorkCompletedAt == null &&
            (s.Trip.Status == TripStatus.InProgress || s.Trip.Status == TripStatus.Paused))
            .Select(s => new { s.Id, s.TripId, s.Trip.TripCode, DriverName = s.Trip.CurrentDriver == null ? null : s.Trip.CurrentDriver.FullName,
                s.PlannedSequence, Deadline = s.RequestStop.WindowEndAt!.Value }).ToArrayAsync(ct);
        var items = new List<NotificationFeedItem>();
        foreach (var t in waiting) items.Add(new($"waiting:{t.Id:D20}", NotificationKinds.WaitingAssignment, t.Id, t.TripCode, null,
            "Chuyến chờ phân công", $"{t.TripCode}: chưa phân công, dự kiến bắt đầu trước hết hôm nay.", t.Start));
        foreach (var s in overdue) items.Add(new($"overdue:{s.Id:D20}", NotificationKinds.OverdueDelivery, s.TripId, s.TripCode, s.DriverName,
            "Điểm giao quá hạn", $"{s.TripCode} · điểm giao thứ {s.PlannedSequence}: đã qua hạn giao và chưa xử lý xong.", s.Deadline));
        foreach (var t in locations.Where(t => t.DriverId != null))
        {
            if (t.Position == null) items.Add(new($"missing:{t.TripId:D20}:{t.DriverId}", NotificationKinds.MissingGps, t.TripId, t.TripCode,
                t.DriverName, "Chuyến chưa có GPS", $"{t.TripCode}: chưa có vị trí của tài xế hiện hành từ khi bắt đầu công việc.", t.WorkStartedAt));
            else if (now - t.Position.RecordedAt > TimeSpan.FromSeconds(GpsStaleSeconds))
                items.Add(new($"stale:{t.TripId:D20}:{t.DriverId}", NotificationKinds.StaleGps, t.TripId, t.TripCode, t.DriverName,
                    "GPS đã cũ", $"{t.TripCode}: vị trí cuối quá {GpsStaleSeconds} giây. Cần kiểm tra kết nối Driver.",
                    t.Position.RecordedAt, t.Position.IsSimulated));
        }
        return new(items, locations);
    }
}
