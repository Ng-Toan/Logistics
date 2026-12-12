using Logistics.Contracts.Dashboard;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Dashboard;

// Dashboard-only seam for the existing, read-only fulfillment evidence projection.
public interface IDashboardCompletionReader
{
    Task<IReadOnlyDictionary<long, RequestFulfillment>> ReadAsync(long[] ids, CancellationToken ct);
}

public sealed class DashboardInsightsReader(LogisticsDbContext db, IDashboardCompletionReader? completion = null, OperationalAlertReader? operations = null)
{
    public const int GpsStaleSeconds = OperationalAlertReader.GpsStaleSeconds;

    public async Task<DashboardInsightsResponse> ReadAsync(DateTimeOffset now, DateOnly date,
        IReadOnlyCollection<long> previewTripIds, CancellationToken ct)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var end = start.AddDays(1);
        var (values, excluded) = await FinanceAsync(now, date, ct);
        var deliveries = await db.TripStops.AsNoTracking().Where(s => s.StopType == StopType.Delivery &&
            !s.SkippedNoCargo && s.Trip.Request.DeletedAt == null &&
            (s.Status == TripStopStatus.Completed || s.Status == TripStopStatus.Partial || s.Status == TripStopStatus.Failed) &&
            (s.CompletedAt >= start && s.CompletedAt < end || s.CompletedAt == null &&
                (s.Trip.ExecutionStartAt ?? s.Trip.PlannedStartAt) >= start &&
                (s.Trip.ExecutionStartAt ?? s.Trip.PlannedStartAt) < end))
            .Select(s => new { s.Status, s.CompletedAt, Deadline = s.RequestStop.WindowEndAt }).ToListAsync(ct);
        var evaluated = deliveries.Where(s => s.CompletedAt != null && s.CompletedAt <= now && s.Deadline != null).ToArray();
        var onTime = evaluated.Count(s => s.Status == TripStopStatus.Completed && s.CompletedAt <= s.Deadline);
        var snapshot = await (operations ?? new OperationalAlertReader(db)).ReadAsync(now, date, ct);
        var live = snapshot.Locations.Where(r => previewTripIds.Contains(r.TripId)).OrderBy(r => r.TripId)
            .Select(r => new DashboardLiveTrip(r.TripId, r.TripCode, r.DriverId, r.DriverName, r.WorkStartedAt,
                r.Position == null ? null : new(r.Position.Id, r.Position.Latitude, r.Position.Longitude,
                    r.Position.RecordedAt, r.Position.IsSimulated))).ToArray();
        var alerts = new List<DashboardAlertResponse>();
        Add("WaitingAssignment", "chuyến chờ phân công", "Chuyến dự kiến bắt đầu trước hết hôm nay, chưa được phân công.");
        Add("OverdueDelivery", "điểm giao quá hạn", "Đã qua hạn giao và điểm vẫn chưa xử lý xong; không phải dự báo thời gian đến.");
        Add("StaleGps", "chuyến có GPS đã cũ", $"Vị trí cuối quá {GpsStaleSeconds} giây. Cần kiểm tra kết nối Driver.");
        Add("MissingGps", "chuyến chưa có GPS", "Chưa có vị trí của tài xế hiện hành từ khi bắt đầu công việc.");
        return new(excluded == 0 ? values[^1].Amount : null, excluded, onTime, evaluated.Length,
            deliveries.Count - evaluated.Length, values, alerts, live);

        void Add(string kind, string title, string description)
        {
            var ids = snapshot.Items.Where(n => n.Kind == kind).Select(n => n.TripId).ToArray();
            if (ids.Length == 0) return;
            var unique = ids.Distinct().ToArray();
            alerts.Add(new(kind, $"{ids.Length} {title}", description, ids.Length, unique.Length == 1 ? unique[0] : null));
        }
    }

    private async Task<(DashboardDailyValue[] Values, int Excluded)> FinanceAsync(DateTimeOffset now, DateOnly date, CancellationToken ct)
    {
        var amounts = Enumerable.Range(0, 7).ToDictionary(i => date.AddDays(i - 6), _ => 0m);
        var roots = await db.TransportRequests.AsNoTracking().Where(r => r.DeletedAt == null &&
            r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null &&
            (r.Status == TransportRequestStatus.Completed || r.Status == TransportRequestStatus.Closed))
            .Select(r => r.Id).ToArrayAsync(ct);
        if (roots.Length == 0) return (Days(), 0);
        var contracts = await (from current in db.CurrentContractRecords.AsNoTracking()
            join contract in db.Contracts.AsNoTracking() on current.ContractId equals contract.Id
            where roots.Contains(current.RequestId) && contract.RequestId == current.RequestId &&
                contract.Status == ContractStatus.Active && contract.AcceptedAt != null
            select new { Root = current.RequestId, contract.Id, contract.TotalAmount }).ToDictionaryAsync(c => c.Root, ct);
        var evidence = new Dictionary<long, RequestFulfillment>();
        foreach (var batch in roots.Chunk(100))
        {
            var part = completion == null ? await RequestFulfillmentService.LoadAsync(db, batch, null, ct)
                : await completion.ReadAsync(batch, ct);
            foreach (var pair in part) evidence[pair.Key] = pair.Value;
        }
        var ids = evidence.Values.SelectMany(e => e.Executions).Where(e => e.TripId != null)
            .Select(e => e.TripId!.Value).Distinct().ToArray();
        var completed = await db.Trips.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.CompletedAt }).ToDictionaryAsync(t => t.Id, t => t.CompletedAt, ct);
        var excluded = 0;
        foreach (var root in roots)
        {
            if (!contracts.TryGetValue(root, out var contract) || !evidence.TryGetValue(root, out var progress) ||
                !progress.TransportCompleted || progress.NeedsStatusReconciliation || !progress.CurrentContractActive ||
                progress.RootRequestId != root || progress.CurrentContractId != contract.Id)
            { excluded++; continue; }
            var trips = progress.Executions.Where(e => e.TripId != null).Select(e => e.TripId!.Value).Distinct().ToArray();
            if (trips.Length == 0 || trips.Any(id => !completed.TryGetValue(id, out var at) || at == null))
            { excluded++; continue; }
            // Use the final operational reconciliation in the entire original/redelivery chain, never UpdatedAt.
            var finished = completed.Where(p => trips.Contains(p.Key)).Max(p => p.Value)!.Value;
            if (finished > now) { excluded++; continue; }
            var day = DateOnly.FromDateTime(finished.ToOffset(TimeSpan.FromHours(7)).DateTime);
            if (amounts.ContainsKey(day)) amounts[day] += contract.TotalAmount;
        }
        return (Days(), excluded);
        DashboardDailyValue[] Days() => amounts.OrderBy(p => p.Key).Select(p => new DashboardDailyValue(p.Key, p.Value)).ToArray();
    }
}
