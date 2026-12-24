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

public sealed class DashboardInsightsReader(LogisticsDbContext db, IDashboardCompletionReader? completion = null, OperationalAlertReader? operations = null,
    Logistics.Application.Settings.ISystemSettingsReader? settings = null)
{
    public const int GpsStaleSeconds = OperationalAlertReader.GpsStaleSeconds;

    public async Task<DashboardInsightsResponse> ReadAsync(DateTimeOffset now, DateOnly date,
        IReadOnlyCollection<long> previewTripIds, CancellationToken ct)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var end = start.AddDays(1);
        var (values, exclusions) = await FinanceAsync(now, date, ct);
        var timing = await new RequestDeliveryTimingReader(db, completion).ReadAsync(now, ct);
        var deliveries = timing.Where(r => r.FinishedAt >= start && r.FinishedAt < end ||
            r.FinishedAt == null && (r.RequestedAt >= start && r.RequestedAt < end || r.RequestedAt == null && r.Started)).ToArray();
        var evaluated = deliveries.Where(r => r.OnTime.HasValue).ToArray();
        var onTime = evaluated.Count(r => r.OnTime == true);
        var snapshot = await (operations ?? new OperationalAlertReader(db, completion)).ReadAsync(now, date, ct);
        var live = snapshot.Locations.Where(r => previewTripIds.Contains(r.TripId)).OrderBy(r => r.TripId)
            .Select(r => new DashboardLiveTrip(r.TripId, r.TripCode, r.DriverId, r.DriverName, r.WorkStartedAt,
                r.Position == null ? null : new(r.Position.Id, r.Position.Latitude, r.Position.Longitude,
                    r.Position.RecordedAt, r.Position.IsSimulated))).ToArray();
        var alerts = new List<DashboardAlertResponse>();
        Add("WaitingAssignment", "chuyến chờ phân công", "Chuyến dự kiến bắt đầu trước hết hôm nay, chưa được phân công.");
        Add("OverdueDelivery", "yêu cầu quá giờ khách cần kiểm tra", "Đã qua giờ giao khách mong muốn; xem căn cứ hoàn tất giao/dỡ của toàn yêu cầu.");
        var staleSeconds = settings is null ? GpsStaleSeconds : (await settings.ReadAsync(ct)).GpsStaleSeconds;
        live = live.Select(t => t with { GpsStaleSeconds=staleSeconds }).ToArray();
        Add("StaleGps", "chuyến có GPS đã cũ", $"Vị trí cuối quá {staleSeconds} giây. Cần kiểm tra kết nối Driver.");
        Add("MissingGps", "chuyến chưa có GPS", "Chưa có vị trí của tài xế hiện hành từ khi bắt đầu công việc.");
        return new(exclusions.Length == 0 ? values[^1].Amount : null, exclusions.Length, onTime, evaluated.Length,
            deliveries.Length - evaluated.Length, values, alerts, live) { FinanceExclusions = exclusions, CustomerOnTimePercentage = evaluated.Length == 0 ? null : 100m * onTime / evaluated.Length };

        void Add(string kind, string title, string description)
        {
            var ids = snapshot.Items.Where(n => n.Kind == kind).Select(n => n.TripId).ToArray();
            if (ids.Length == 0) return;
            var unique = ids.Distinct().ToArray();
            alerts.Add(new(kind, $"{ids.Length} {title}", description, ids.Length, unique.Length == 1 ? unique[0] : null));
        }
    }

    private async Task<(DashboardDailyValue[] Values, DashboardFinanceExclusion[] Exclusions)> FinanceAsync(DateTimeOffset now, DateOnly date, CancellationToken ct)
    {
        var amounts = Enumerable.Range(0, 7).ToDictionary(i => date.AddDays(i - 6), _ => 0m);
        var roots = await db.TransportRequests.AsNoTracking().Where(r => r.DeletedAt == null &&
            r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null &&
            (r.Status == TransportRequestStatus.Completed || r.Status == TransportRequestStatus.Closed))
            .Select(r => new { r.Id, r.FrameworkAgreementId, r.AgreedTotalAmount }).ToArrayAsync(ct);
        if (roots.Length == 0) return (Days(), []);
        var rootIds = roots.Select(r => r.Id).ToArray();
        var standardIds = roots.Where(r => r.FrameworkAgreementId == null).Select(r => r.Id).ToArray();
        var contracts = await (from current in db.CurrentContractRecords.AsNoTracking()
            join contract in db.Contracts.AsNoTracking() on current.ContractId equals contract.Id
            where standardIds.Contains(current.RequestId) && contract.RequestId == current.RequestId &&
                contract.Status == ContractStatus.Active && contract.AcceptedAt != null
            select new { Root = current.RequestId, contract.Id, contract.TotalAmount }).ToDictionaryAsync(c => c.Root, ct);
        var evidence = new Dictionary<long, RequestFulfillment>();
        foreach (var batch in rootIds.Chunk(100))
        {
            var part = completion == null ? await RequestFulfillmentService.LoadAsync(db, batch, null, ct)
                : await completion.ReadAsync(batch, ct);
            foreach (var pair in part) evidence[pair.Key] = pair.Value;
        }
        var exclusions = new List<DashboardFinanceExclusion>();
        foreach (var root in roots)
        {
            contracts.TryGetValue(root.Id, out var contract);
            evidence.TryGetValue(root.Id, out var progress);
            var issue = progress == null ? "MissingFulfillmentEvidence"
                : !progress.TransportCompleted ? string.Join(", ", progress.CompletionBlockers)
                : progress.NeedsStatusReconciliation ? "FulfillmentStatusNeedsReconciliation"
                : progress.RootRequestId != root.Id ? "FulfillmentRootMismatch" : null;
            decimal amount = 0;
            if (issue == null && progress is not null)
            {
                if (root.FrameworkAgreementId is long agreementId)
                {
                    if (!progress.FrameworkSettlementReady || progress.FrameworkAgreementId != agreementId
                        || progress.CurrentContractId != null || root.AgreedTotalAmount is not > 0
                        || progress.AgreedTotalAmount != root.AgreedTotalAmount)
                        issue = "FrameworkAgreementNeedsReview";
                    else
                        amount = root.AgreedTotalAmount.Value;
                }
                else if (contract == null)
                    issue = "MissingCurrentActiveContract";
                else if (!progress.CurrentContractActive)
                    issue = "CurrentContractNeedsReview";
                else if (progress.CurrentContractId != contract.Id || progress.FrameworkAgreementId != null)
                    issue = "CurrentContractMismatch";
                else
                    amount = contract.TotalAmount;
            }
            if (issue != null) { exclusions.Add(new(root.Id, issue)); continue; }
            var dates = await FulfillmentCompletionEvidence.ReadAsync(db, progress!, now, ct);
            if (dates.OperationsFinishedAt is not { } finished) { exclusions.Add(new(root.Id, dates.Issue ?? "MissingOperationalCompletionTime")); continue; }
            var day = DateOnly.FromDateTime(finished.ToOffset(TimeSpan.FromHours(7)).DateTime);
            if (amounts.ContainsKey(day)) amounts[day] += amount;
        }
        return (Days(), exclusions.ToArray());
        DashboardDailyValue[] Days() => amounts.OrderBy(p => p.Key).Select(p => new DashboardDailyValue(p.Key, p.Value)).ToArray();
    }
}
