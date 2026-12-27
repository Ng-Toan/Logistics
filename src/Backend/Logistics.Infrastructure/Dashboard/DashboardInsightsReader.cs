using Logistics.Application.Contracts;
using Logistics.Application.Staff;
using Logistics.Contracts.Dashboard;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Dashboard;

// Dashboard-only seam for the existing, read-only fulfillment evidence projection.
public interface IDashboardCompletionReader
{
    Task<IReadOnlyDictionary<long, RequestFulfillment>> ReadAsync(long[] ids, CancellationToken ct);
}

public sealed class DashboardInsightsReader(
    LogisticsDbContext db,
    IDashboardCompletionReader? completion = null,
    OperationalAlertReader? operations = null,
    Logistics.Application.Settings.ISystemSettingsReader? settings = null,
    IOptions<StaffWorkflowOptions>? staffWorkflow = null)
{
    public const int GpsStaleSeconds = OperationalAlertReader.GpsStaleSeconds;

    private static readonly (TripStatus Status, string Label)[] TripStatusOrder =
    [
        (TripStatus.WaitingAssignment, "Chờ phân công"),
        (TripStatus.Assigned, "Đã phân công"),
        (TripStatus.InProgress, "Đang thực hiện"),
        (TripStatus.Paused, "Tạm dừng"),
        (TripStatus.AwaitingReconciliation, "Chờ đối soát"),
        (TripStatus.Completed, "Hoàn thành"),
        (TripStatus.Failed, "Thất bại"),
        (TripStatus.Cancelled, "Đã hủy")
    ];

    public Task<DashboardInsightsResponse> ReadAsync(
        DateTimeOffset now,
        DateOnly date,
        IReadOnlyCollection<long> previewTripIds,
        CancellationToken ct) =>
        ReadAsync(now, date, previewTripIds, ct, trendDays: 7);

    public async Task<DashboardInsightsResponse> ReadAsync(
        DateTimeOffset now,
        DateOnly date,
        IReadOnlyCollection<long> previewTripIds,
        CancellationToken ct,
        int trendDays)
    {
        var vietnamOffset = TimeSpan.FromHours(7);
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), vietnamOffset).ToUniversalTime();
        var end = start.AddDays(1);

        var (values, exclusions, hasTodayOrUnknownExclusion) = await FinanceAsync(now, date, trendDays, ct);
        var timing = await new RequestDeliveryTimingReader(db, completion).ReadAsync(now, ct);
        var deliveries = timing.Where(r =>
            r.FinishedAt >= start && r.FinishedAt < end
            || r.FinishedAt == null && (r.RequestedAt >= start && r.RequestedAt < end || r.RequestedAt == null && r.Started))
            .ToArray();
        var evaluated = deliveries.Where(r => r.OnTime.HasValue).ToArray();
        var onTime = evaluated.Count(r => r.OnTime == true);

        var snapshot = await (operations ?? new OperationalAlertReader(db, completion, settings))
            .ReadAsync(now, date, ct, preloadedTiming: timing);

        var staleSeconds = settings is null
            ? GpsStaleSeconds
            : (await settings.ReadAsync(ct)).GpsStaleSeconds;

        var live = snapshot.Locations
            .Where(r => previewTripIds.Contains(r.TripId))
            .OrderBy(r => r.TripId)
            .Select(r => new DashboardLiveTrip(
                r.TripId,
                r.TripCode,
                r.DriverId,
                r.DriverName,
                r.WorkStartedAt,
                r.Position == null
                    ? null
                    : new(
                        r.Position.Id,
                        r.Position.Latitude,
                        r.Position.Longitude,
                        r.Position.RecordedAt,
                        r.Position.IsSimulated))
            {
                GpsStaleSeconds = staleSeconds
            })
            .ToArray();

        var alerts = new List<DashboardAlertResponse>();
        Add("WaitingAssignment", "chuyến chờ phân công", "Chuyến dự kiến bắt đầu trước hết hôm nay, chưa được phân công.");
        Add("OverdueDelivery", "yêu cầu quá giờ khách cần kiểm tra", "Đã qua giờ giao khách mong muốn; xem căn cứ hoàn tất giao/dỡ của toàn yêu cầu.");
        Add("StaleGps", "chuyến có GPS đã cũ", $"Vị trí cuối quá {staleSeconds} giây. Cần kiểm tra kết nối Driver.");
        Add("MissingGps", "chuyến chưa có GPS", "Chưa có vị trí của tài xế hiện hành từ khi bắt đầu công việc.");

        var (dailyTripCounts, todayTripStatuses) = await ReadTripAggregatesAsync(date, start, end, trendDays, ct);
        var pendingWork = await ReadPendingWorkAsync(ct);

        return new(
            hasTodayOrUnknownExclusion ? null : values[^1].Amount,
            exclusions.Length,
            onTime,
            evaluated.Length,
            deliveries.Length - evaluated.Length,
            values,
            alerts,
            live)
        {
            FinanceExclusions = exclusions,
            CustomerOnTimePercentage = evaluated.Length == 0 ? null : 100m * onTime / evaluated.Length,
            TrendDays = trendDays,
            DailyTripCounts = dailyTripCounts,
            TodayTripStatuses = todayTripStatuses,
            PendingWork = pendingWork
        };

        void Add(string kind, string title, string description)
        {
            var ids = snapshot.Items.Where(n => n.Kind == kind).Select(n => n.TripId).ToArray();
            if (ids.Length == 0)
            {
                return;
            }

            var unique = ids.Distinct().ToArray();
            alerts.Add(new(kind, $"{ids.Length} {title}", description, ids.Length, unique.Length == 1 ? unique[0] : null));
        }
    }

    private async Task<(DashboardDailyTripCount[] DailyCounts, DashboardTripStatusCount[] TodayStatuses)> ReadTripAggregatesAsync(
        DateOnly date,
        DateTimeOffset todayStartUtc,
        DateTimeOffset todayEndUtc,
        int trendDays,
        CancellationToken ct)
    {
        var vietnamOffset = TimeSpan.FromHours(7);
        var trendStartUtc = todayStartUtc.AddDays(-(trendDays - 1));

        var tripBuckets = await db.Trips
            .AsNoTracking()
            .Where(t =>
                t.Request.DeletedAt == null
                && (t.ExecutionStartAt ?? t.PlannedStartAt) >= trendStartUtc
                && (t.ExecutionStartAt ?? t.PlannedStartAt) < todayEndUtc)
            .Select(t => new
            {
                StartAt = t.ExecutionStartAt ?? t.PlannedStartAt,
                t.Status
            })
            .ToArrayAsync(ct);

        var dailyCounts = Enumerable.Range(0, trendDays)
            .ToDictionary(i => date.AddDays(i - (trendDays - 1)), _ => 0);

        var todayStatusCounts = TripStatusOrder.ToDictionary(x => x.Status, _ => 0);

        foreach (var row in tripBuckets)
        {
            var localDay = DateOnly.FromDateTime(row.StartAt.ToOffset(vietnamOffset).DateTime);
            if (dailyCounts.ContainsKey(localDay))
            {
                dailyCounts[localDay]++;
            }

            if (row.StartAt >= todayStartUtc && row.StartAt < todayEndUtc)
            {
                todayStatusCounts[row.Status] = todayStatusCounts.GetValueOrDefault(row.Status) + 1;
            }
        }

        var orderedDaily = dailyCounts
            .OrderBy(p => p.Key)
            .Select(p => new DashboardDailyTripCount(p.Key, p.Value))
            .ToArray();

        var orderedStatuses = TripStatusOrder
            .Select(item => new DashboardTripStatusCount(
                item.Status.ToString(),
                item.Label,
                todayStatusCounts.GetValueOrDefault(item.Status)))
            .ToArray();

        return (orderedDaily, orderedStatuses);
    }

    private async Task<DashboardPendingWorkSummary> ReadPendingWorkAsync(CancellationToken ct)
    {
        var pendingRequests = await db.TransportRequests
            .AsNoTracking()
            .CountAsync(r =>
                r.DeletedAt == null
                && r.Status == TransportRequestStatus.PendingReview, ct);

        var internalReviewEnabled = staffWorkflow?.Value.Enabled == true;
        int? pendingQuotations = null;
        int? pendingContracts = null;

        if (internalReviewEnabled)
        {
            pendingQuotations = await db.Quotations
                .AsNoTracking()
                .CountAsync(q =>
                    q.Request.DeletedAt == null
                    && q.Request.Status == TransportRequestStatus.Approved
                    && q.Status == QuotationStatus.Draft
                    && q.InternalReviewStatus == InternalReviewStatus.PendingReview, ct);

            var contractCandidates = await db.Contracts
                .AsNoTracking()
                .Where(c =>
                    c.Request.DeletedAt == null
                    && c.Request.Status == TransportRequestStatus.Approved
                    && c.Status == ContractStatus.Draft
                    && c.InternalReviewStatus == InternalReviewStatus.PendingReview)
                .Select(c => new { c.Id, c.RequestId })
                .ToArrayAsync(ct);

            if (contractCandidates.Length == 0)
            {
                pendingContracts = 0;
            }
            else
            {
                var requestIds = contractCandidates.Select(c => c.RequestId).Distinct().ToArray();

                var pointers = await db.CurrentContractRecords
                    .AsNoTracking()
                    .Where(x => requestIds.Contains(x.RequestId))
                    .ToDictionaryAsync(x => x.RequestId, x => (long?)x.ContractId, ct);

                var identitiesByRequest = (await db.Contracts
                    .AsNoTracking()
                    .Where(c => requestIds.Contains(c.RequestId))
                    .Select(c => new { c.RequestId, c.Id, c.Status, c.AcceptedAt })
                    .ToArrayAsync(ct))
                    .GroupBy(c => c.RequestId)
                    .ToDictionary(
                        g => g.Key,
                        g => (IReadOnlyList<ContractIdentity>)g
                            .Select(c => new ContractIdentity(c.Id, c.Status, c.AcceptedAt))
                            .ToArray());

                pendingContracts = contractCandidates.Count(candidate =>
                {
                    pointers.TryGetValue(candidate.RequestId, out var pointer);
                    identitiesByRequest.TryGetValue(candidate.RequestId, out var identities);
                    var resolution = ContractFoundationRules.Resolve(pointer, identities ?? []);
                    return resolution.State == CurrentContractState.Resolved
                        && resolution.ContractId == candidate.Id;
                });
            }
        }

        var openIncidents = await db.Incidents
            .AsNoTracking()
            .CountAsync(i =>
                i.Trip.Request.DeletedAt == null
                && (i.Status == IncidentStatus.Open || i.Status == IncidentStatus.InProgress), ct);

        var cannotContinueIncidents = await db.Incidents
            .AsNoTracking()
            .CountAsync(i =>
                i.Trip.Request.DeletedAt == null
                && (i.Status == IncidentStatus.Open || i.Status == IncidentStatus.InProgress)
                && i.ContinuationStatus == "CANNOT_CONTINUE", ct);

        var awaitingReconciliationTrips = await db.Trips
            .AsNoTracking()
            .CountAsync(t =>
                t.Request.DeletedAt == null
                && t.Status == TripStatus.AwaitingReconciliation, ct);

        return new DashboardPendingWorkSummary(
            internalReviewEnabled,
            pendingRequests,
            pendingQuotations,
            pendingContracts,
            openIncidents,
            cannotContinueIncidents,
            awaitingReconciliationTrips);
    }

    private async Task<(DashboardDailyValue[] Values, DashboardFinanceExclusion[] Exclusions, bool HasTodayOrUnknownExclusion)> FinanceAsync(
        DateTimeOffset now,
        DateOnly date,
        int trendDays,
        CancellationToken ct)
    {
        var amounts = Enumerable.Range(0, trendDays).ToDictionary(i => date.AddDays(i - (trendDays - 1)), _ => 0m);
        var roots = await db.TransportRequests.AsNoTracking()
            .Where(r =>
                r.DeletedAt == null
                && r.RequestType == TransportRequestType.Normal
                && r.ParentRequestId == null
                && (r.Status == TransportRequestStatus.Completed || r.Status == TransportRequestStatus.Closed))
            .Select(r => new { r.Id, r.FrameworkAgreementId, r.AgreedTotalAmount })
            .ToArrayAsync(ct);

        if (roots.Length == 0)
        {
            return (Days(), [], false);
        }

        var rootIds = roots.Select(r => r.Id).ToArray();
        var standardIds = roots.Where(r => r.FrameworkAgreementId == null).Select(r => r.Id).ToArray();
        var contracts = await (
            from current in db.CurrentContractRecords.AsNoTracking()
            join contract in db.Contracts.AsNoTracking() on current.ContractId equals contract.Id
            where standardIds.Contains(current.RequestId)
                && contract.RequestId == current.RequestId
                && contract.Status == ContractStatus.Active
                && contract.AcceptedAt != null
            select new { Root = current.RequestId, contract.Id, contract.TotalAmount })
            .ToDictionaryAsync(c => c.Root, ct);

        var evidence = new Dictionary<long, RequestFulfillment>();
        foreach (var batch in rootIds.Chunk(100))
        {
            var part = completion == null
                ? await RequestFulfillmentService.LoadAsync(db, batch, null, ct)
                : await completion.ReadAsync(batch, ct);
            foreach (var pair in part)
            {
                evidence[pair.Key] = pair.Value;
            }
        }

        var exclusions = new List<DashboardFinanceExclusion>();
        var excludedCandidates = new List<(long RootId, RequestFulfillment? Progress, string Issue)>();
        var eligible = new List<(long RootId, RequestFulfillment Progress, decimal Amount)>();
        foreach (var root in roots)
        {
            contracts.TryGetValue(root.Id, out var contract);
            evidence.TryGetValue(root.Id, out var progress);
            var issue = progress == null
                ? "MissingFulfillmentEvidence"
                : !progress.TransportCompleted
                    ? string.Join(", ", progress.CompletionBlockers)
                    : progress.NeedsStatusReconciliation
                        ? "FulfillmentStatusNeedsReconciliation"
                        : progress.RootRequestId != root.Id
                            ? "FulfillmentRootMismatch"
                            : null;
            decimal amount = 0;
            if (issue == null && progress is not null)
            {
                if (root.FrameworkAgreementId is long agreementId)
                {
                    if (!progress.FrameworkSettlementReady
                        || progress.FrameworkAgreementId != agreementId
                        || progress.CurrentContractId != null
                        || root.AgreedTotalAmount is not > 0
                        || progress.AgreedTotalAmount != root.AgreedTotalAmount)
                    {
                        issue = "FrameworkAgreementNeedsReview";
                    }
                    else
                    {
                        amount = root.AgreedTotalAmount.Value;
                    }
                }
                else if (contract == null)
                {
                    issue = "MissingCurrentActiveContract";
                }
                else if (!progress.CurrentContractActive)
                {
                    issue = "CurrentContractNeedsReview";
                }
                else if (progress.CurrentContractId != contract.Id || progress.FrameworkAgreementId != null)
                {
                    issue = "CurrentContractMismatch";
                }
                else
                {
                    amount = contract.TotalAmount;
                }
            }

            if (issue != null)
            {
                excludedCandidates.Add((root.Id, progress, issue));
                continue;
            }

            eligible.Add((root.Id, progress!, amount));
        }

        var progressesToDate = eligible
            .Select(x => x.Progress)
            .Concat(excludedCandidates
                .Where(x => x.Progress is not null && x.Progress.RootRequestId == x.RootId)
                .Select(x => x.Progress!))
            .ToArray();

        IReadOnlyDictionary<long, FulfillmentCompletionEvidence> datesByRequestId = progressesToDate.Length == 0
            ? new Dictionary<long, FulfillmentCompletionEvidence>()
            : await FulfillmentCompletionEvidence.ReadManyAsync(db, progressesToDate, now, ct);

        var vietnamOffset = TimeSpan.FromHours(7);
        var hasTodayOrUnknownExclusion = false;

        foreach (var (rootId, progress, issue) in excludedCandidates)
        {
            exclusions.Add(new(rootId, issue));
            if (progress is null
                || progress.RootRequestId != rootId
                || !datesByRequestId.TryGetValue(progress.RequestId, out var dates)
                || dates.OperationsFinishedAt is not { } finished)
            {
                hasTodayOrUnknownExclusion = true;
            }
            else
            {
                var finishedDay = DateOnly.FromDateTime(finished.ToOffset(vietnamOffset).DateTime);
                if (finishedDay == date)
                {
                    hasTodayOrUnknownExclusion = true;
                }
            }
        }

        foreach (var item in eligible)
        {
            if (!datesByRequestId.TryGetValue(item.Progress.RequestId, out var dates)
                || dates.OperationsFinishedAt is not { } finished)
            {
                exclusions.Add(new(item.RootId, dates?.Issue ?? "MissingOperationalCompletionTime"));
                hasTodayOrUnknownExclusion = true;
                continue;
            }

            var day = DateOnly.FromDateTime(finished.ToOffset(vietnamOffset).DateTime);
            if (amounts.ContainsKey(day))
            {
                amounts[day] += item.Amount;
            }
        }

        return (Days(), exclusions.ToArray(), hasTodayOrUnknownExclusion);

        DashboardDailyValue[] Days() =>
            amounts.OrderBy(p => p.Key).Select(p => new DashboardDailyValue(p.Key, p.Value)).ToArray();
    }
}
