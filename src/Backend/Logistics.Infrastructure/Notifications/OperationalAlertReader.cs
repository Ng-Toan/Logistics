using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Dashboard;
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
public sealed class OperationalAlertReader(LogisticsDbContext db, IDashboardCompletionReader? completion = null,
    Logistics.Application.Settings.ISystemSettingsReader? settings = null)
{
    public const int GpsStaleSeconds = 90;

    public Task<OperationalAlerts> ReadAsync(DateTimeOffset now, DateOnly date, CancellationToken ct) =>
        ReadAsync(now, date, ct, preloadedTiming: null);

    public async Task<OperationalAlerts> ReadAsync(
        DateTimeOffset now,
        DateOnly date,
        CancellationToken ct,
        IReadOnlyList<RequestDeliveryTiming>? preloadedTiming)
    {
        var staleSeconds = settings is null ? GpsStaleSeconds : (await settings.ReadAsync(ct)).GpsStaleSeconds;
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
        // Treat any non-null preloadedTiming (including empty) as authoritative so callers avoid duplicate reads.
        var timing = preloadedTiming ?? await new RequestDeliveryTimingReader(db, completion).ReadAsync(now, ct);
        var overdue = timing.Where(r => r.RequestedAt < now && r.Started &&
            r.FinishedAt == null).ToArray();
        var items = new List<NotificationFeedItem>();
        foreach (var t in waiting) items.Add(new($"waiting:{t.Id:D20}", NotificationKinds.WaitingAssignment, t.Id, t.TripCode, null,
            "Chuyến chờ phân công", $"{t.TripCode}: chưa phân công, dự kiến bắt đầu trước hết hôm nay.", t.Start));
        foreach (var r in overdue.Where(r => r.TripId != null)) items.Add(new($"overdue:{r.RootId:D20}", NotificationKinds.OverdueDelivery,
            r.TripId!.Value, r.TripCode, null, "Yêu cầu quá giờ khách cần kiểm tra",
            $"{r.RequestCode}: đã qua giờ giao khách mong muốn; " + (r.FinishedAt == null
                ? "chưa đủ căn cứ xác nhận hoàn tất giao/dỡ." : "đã hoàn tất giao/dỡ sau giờ mong muốn."), r.RequestedAt!.Value));
        foreach (var t in locations.Where(t => t.DriverId != null))
        {
            if (t.Position == null) items.Add(new($"missing:{t.TripId:D20}:{t.DriverId}", NotificationKinds.MissingGps, t.TripId, t.TripCode,
                t.DriverName, "Chuyến chưa có GPS", $"{t.TripCode}: chưa có vị trí của tài xế hiện hành từ khi bắt đầu công việc.", t.WorkStartedAt));
            else if (now - t.Position.RecordedAt > TimeSpan.FromSeconds(staleSeconds))
                items.Add(new($"stale:{t.TripId:D20}:{t.DriverId}", NotificationKinds.StaleGps, t.TripId, t.TripCode, t.DriverName,
                    "GPS đã cũ", $"{t.TripCode}: vị trí cuối quá {staleSeconds} giây. Cần kiểm tra kết nối Driver.",
                    t.Position.RecordedAt, t.Position.IsSimulated));
        }
        return new(items, locations);
    }
}
