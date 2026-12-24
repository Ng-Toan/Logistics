using System.Data;
using Logistics.Application.Reports;
using Logistics.Application.Settings;
using Logistics.Contracts.Reports;
using Logistics.Contracts.Settings;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Reports;

public sealed class ReportReadService(
    LogisticsDbContext db,
    AdoNetReportReader adoReader,
    ISystemSettingsReader settingsReader,
    TimeProvider clock) : IReportReadService
{
    public async Task<ReportSnapshot> ReadSummaryAsync(
        ReportQuery query,
        CancellationToken cancellationToken = default)
    {
        var normalized = ReportFilterValidator.ValidateAndNormalize(query);
        var now = clock.GetUtcNow();

        ReportSnapshot snapshotWithoutHeader;
        if (db.Database.IsNpgsql())
        {
            if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            {
                throw new InvalidOperationException(
                    "ReportReadService requires no existing or ambient transaction.");
            }

            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            try
            {
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
                snapshotWithoutHeader = await BuildSnapshotCoreAsync(normalized, now, cancellationToken);
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Disposal handles broken connections after cancellation or network failures.
                }

                throw;
            }
        }
        else
        {
            snapshotWithoutHeader = await BuildSnapshotCoreAsync(normalized, now, cancellationToken);
        }

        // Read company header after releasing the read-only snapshot transaction.
        var settings = await settingsReader.ReadAsync(cancellationToken);
        var header = new ReportCompanyHeader(
            string.IsNullOrWhiteSpace(settings.CompanyName) ? "CÔNG TY LOGISTICS" : settings.CompanyName,
            settings.CompanyAddress,
            settings.CompanyPhone,
            settings.CompanyEmail,
            settings.CompanyTaxCode,
            settings.LogoBytes);

        return snapshotWithoutHeader with { CompanyHeader = header };
    }

    private async Task<ReportSnapshot> BuildSnapshotCoreAsync(
        NormalizedReportQuery normalized,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // 1. EF Core candidate root requests (Completed/Closed NORMAL non-deleted roots).
        var rootsQuery = db.TransportRequests
            .AsNoTracking()
            .Where(r =>
                r.DeletedAt == null
                && r.RequestType == TransportRequestType.Normal
                && r.ParentRequestId == null
                && (r.Status == TransportRequestStatus.Completed || r.Status == TransportRequestStatus.Closed));

        if (normalized.OrderChannel == ReportFilterConstants.ChannelStandard)
        {
            rootsQuery = rootsQuery.Where(r => r.FrameworkAgreementId == null);
        }
        else if (normalized.OrderChannel == ReportFilterConstants.ChannelRegular)
        {
            rootsQuery = rootsQuery.Where(r => r.FrameworkAgreementId != null);
        }

        var roots = await rootsQuery
            .Select(r => new RootCandidate(
                r.Id,
                r.CustomerId,
                r.FrameworkAgreementId,
                r.AgreedTotalAmount,
                r.RequestedDeliveryAt))
            .ToArrayAsync(cancellationToken);

        var standardRootIds = roots
            .Where(r => r.FrameworkAgreementId == null)
            .Select(r => r.Id)
            .ToArray();

        var contracts = standardRootIds.Length == 0
            ? new Dictionary<long, ActiveContractInfo>()
            : await (
                from current in db.CurrentContractRecords.AsNoTracking()
                join contract in db.Contracts.AsNoTracking() on current.ContractId equals contract.Id
                where standardRootIds.Contains(current.RequestId)
                    && contract.RequestId == current.RequestId
                    && contract.Status == ContractStatus.Active
                    && contract.AcceptedAt != null
                select new ActiveContractInfo(current.RequestId, contract.Id, contract.TotalAmount))
                .ToDictionaryAsync(c => c.RootRequestId, cancellationToken);

        var evidence = new Dictionary<long, RequestFulfillment>(roots.Length);
        var completionMap = new Dictionary<long, FulfillmentCompletionEvidence>(roots.Length);

        foreach (var batch in roots.Select(r => r.Id).Chunk(100))
        {
            var part = await RequestFulfillmentService.LoadAsync(db, batch, null, cancellationToken);
            foreach (var pair in part)
            {
                evidence[pair.Key] = pair.Value;
            }

            if (part.Count > 0)
            {
                var dates = await FulfillmentCompletionEvidence.ReadManyAsync(
                    db,
                    part.Values.ToArray(),
                    now,
                    cancellationToken);
                foreach (var pair in dates)
                {
                    completionMap[pair.Key] = pair.Value;
                }
            }
        }

        var isEvidenceUnavailable = !db.Database.IsNpgsql()
            || evidence.Values.Any(v => v.Issues.Contains("TransportEvidenceUnavailable", StringComparer.Ordinal));

        var buckets = ReportFilterValidator.BuildBuckets(
            normalized.FromDate,
            normalized.ToDate,
            normalized.GroupBy);
        var bucketAccumulator = buckets.ToDictionary(
            b => b.BucketKey,
            b => new PeriodAccumulator(b),
            EqualityComparer<DateOnly>.Default);

        decimal knownRevenue = 0m;
        int eligibleRequestCount = 0;
        var periodExclusions = new List<ReportFinanceExclusion>();
        var unattributedIssues = new List<ReportFinanceExclusion>();

        int onTimeCount = 0;
        int lateCount = 0;
        int unevaluatedSlaCount = 0;
        int unattributedOperationalCount = 0;

        var customerStats = new Dictionary<long, CustomerAccumulator>();

        foreach (var root in roots)
        {
            contracts.TryGetValue(root.Id, out var contract);
            evidence.TryGetValue(root.Id, out var progress);
            completionMap.TryGetValue(root.Id, out var dates);

            var (issue, amount) = EvaluateRevenueBasis(root, contract, progress);

            if (dates?.OperationsFinishedAt is not { } finishedAt)
            {
                unattributedIssues.Add(new ReportFinanceExclusion(
                    root.Id,
                    issue ?? dates?.Issue ?? "MissingOperationalCompletionTime",
                    null));
                unattributedOperationalCount++;
                continue;
            }

            var finishedLocalDate = ReportFilterValidator.ToVietnamDate(finishedAt);
            if (finishedLocalDate < normalized.FromDate || finishedLocalDate > normalized.ToDate)
            {
                continue;
            }

            if (issue is not null)
            {
                periodExclusions.Add(new ReportFinanceExclusion(root.Id, issue, finishedAt));
            }
            else
            {
                knownRevenue += amount;
                eligibleRequestCount++;

                var bucketKey = ReportFilterValidator.GetBucketKey(finishedLocalDate, normalized.GroupBy);
                if (bucketAccumulator.TryGetValue(bucketKey, out var bucket))
                {
                    bucket.CompletedRequestCount++;
                    bucket.RecognizedRevenueVnd += amount;
                }

                var stats = GetOrCreateCustomer(customerStats, root.CustomerId);
                stats.CompletedRequestCount++;
                stats.RecognizedRevenueVnd += amount;
                if (root.FrameworkAgreementId.HasValue)
                {
                    stats.HasRegularOrders = true;
                }
                else
                {
                    stats.HasStandardOrders = true;
                }
            }

            // Delivery SLA cohort: roots operationally finished in the selected range.
            if (root.RequestedDeliveryAt is { } deadline && dates.CustomerFinishedAt is { } customerFinished)
            {
                var customerStatsForSla = GetOrCreateCustomer(customerStats, root.CustomerId);
                customerStatsForSla.EvaluatedDeliveryCount++;
                if (customerFinished <= deadline)
                {
                    onTimeCount++;
                    customerStatsForSla.OnTimeDeliveryCount++;
                }
                else
                {
                    lateCount++;
                }
            }
            else
            {
                unevaluatedSlaCount++;
            }
        }

        // 2. Sequential ADO.NET queries on the same RepeatableRead READ ONLY transaction.
        var cashResult = await adoReader.ReadCashCollectedAsync(normalized, cancellationToken);
        var payroll = await adoReader.ReadPayrollAsync(normalized, cancellationToken);
        var operations = await adoReader.ReadOperationsAsync(normalized, cancellationToken);

        // 3. Bucket period cash receipts into RevenueAndCashSeries and aggregate per-customer Option A cash.
        var cashByCustomer = new Dictionary<long, decimal>();
        foreach (var receipt in cashResult.Receipts)
        {
            var paidLocalDate = ReportFilterValidator.ToVietnamDate(receipt.PaidAt);
            var bucketKey = ReportFilterValidator.GetBucketKey(paidLocalDate, normalized.GroupBy);
            if (bucketAccumulator.TryGetValue(bucketKey, out var bucket))
            {
                bucket.CashCollectedVnd += receipt.AmountVnd;
            }

            if (receipt.CustomerId is long customerId)
            {
                cashByCustomer[customerId] = cashByCustomer.GetValueOrDefault(customerId) + receipt.AmountVnd;
            }
        }

        var series = buckets
            .Select(b => bucketAccumulator[b.BucketKey].ToPoint())
            .ToArray();

        // 4. Top 20 customers ordered by RecognizedRevenueVnd DESC, CustomerId ASC.
        var topCustomerIds = customerStats
            .Where(p => p.Value.CompletedRequestCount > 0 || p.Value.RecognizedRevenueVnd > 0m)
            .OrderByDescending(p => p.Value.RecognizedRevenueVnd)
            .ThenBy(p => p.Key)
            .Take(ReportFilterConstants.TopCustomersLimit)
            .Select(p => p.Key)
            .ToArray();

        var customerProfiles = topCustomerIds.Length == 0
            ? new Dictionary<long, (string Code, string Name, bool IsRegular)>()
            : await db.Customers
                .AsNoTracking()
                .Where(c => topCustomerIds.Contains(c.Id))
                .ToDictionaryAsync(
                    c => c.Id,
                    c => (c.CustomerCode, c.CustomerName, c.IsRegular),
                    cancellationToken);

        var topCustomers = topCustomerIds
            .Select(customerId =>
            {
                var stats = customerStats[customerId];
                var profile = customerProfiles.TryGetValue(customerId, out var p)
                    ? p
                    : ($"KH-{customerId}", "Không rõ khách hàng", false);
                var onTimeRate = stats.EvaluatedDeliveryCount == 0
                    ? (decimal?)null
                    : Math.Round(100m * stats.OnTimeDeliveryCount / stats.EvaluatedDeliveryCount, 1);

                var orderChannel = (stats.HasRegularOrders, stats.HasStandardOrders) switch
                {
                    (true, true) => "MIXED",
                    (true, false) => ReportFilterConstants.ChannelRegular,
                    (false, true) => ReportFilterConstants.ChannelStandard,
                    _ => normalized.OrderChannel != ReportFilterConstants.ChannelAll
                        ? normalized.OrderChannel
                        : (profile.Item3 ? ReportFilterConstants.ChannelRegular : ReportFilterConstants.ChannelStandard)
                };

                return new ReportCustomerRow(
                    CustomerId: customerId,
                    CustomerCode: profile.Item1,
                    CustomerName: profile.Item2,
                    OrderChannel: orderChannel,
                    CompletedRequestCount: stats.CompletedRequestCount,
                    RecognizedRevenueVnd: stats.RecognizedRevenueVnd,
                    CashCollectedVnd: cashByCustomer.GetValueOrDefault(customerId),
                    EvaluatedDeliveryCount: stats.EvaluatedDeliveryCount,
                    OnTimeDeliveryCount: stats.OnTimeDeliveryCount,
                    OnTimePercentage: onTimeRate);
            })
            .ToArray();

        var recognizedRevenue = new ReportRecognizedRevenue(
            KnownAmountVnd: knownRevenue,
            IsComplete: !isEvidenceUnavailable
                && periodExclusions.Count == 0
                && unattributedIssues.Count == 0,
            EligibleRequestCount: eligibleRequestCount,
            PeriodExclusions: periodExclusions,
            UnattributedFinanceIssues: unattributedIssues);

        var evaluatedTotal = onTimeCount + lateCount;
        var sla = new ReportDeliverySla(
            CohortLabel: ReportFilterConstants.SlaCohortLabel,
            OnTimeCount: onTimeCount,
            LateCount: lateCount,
            EvaluatedCount: evaluatedTotal,
            UnevaluatedCount: unevaluatedSlaCount,
            UnattributedOperationalCount: unattributedOperationalCount,
            OnTimePercentage: evaluatedTotal == 0
                ? null
                : Math.Round(100m * onTimeCount / evaluatedTotal, 1));

        var (difference, unavailableReason) = ComputeRevenueLessPayroll(
            normalized,
            recognizedRevenue,
            payroll,
            isEvidenceUnavailable);

        return new ReportSnapshot(
            GeneratedAtUtc: now,
            EffectiveQuery: normalized.ToReportQuery(),
            RecognizedRevenue: recognizedRevenue,
            CashCollected: cashResult.Summary,
            Payroll: payroll,
            RevenueLessDriverPayrollVnd: difference,
            RevenueLessDriverPayrollUnavailableReason: unavailableReason,
            RevenueAndCashSeries: series,
            DeliverySla: sla,
            TripCohort: operations.TripCohort,
            IncidentCohort: operations.IncidentCohort,
            TopCustomers: topCustomers,
            DriverOperations: operations.DriverOperations,
            CompanyHeader: new ReportCompanyHeader("CÔNG TY LOGISTICS", null, null, null, null))
        {
            TopCustomersCohortNote = ReportFilterConstants.TopCustomersCohortNote,
            IsEvidenceUnavailable = isEvidenceUnavailable
        };
    }

    // Verbatim parity with DashboardInsightsReader.FinanceAsync.
    private static (string? Issue, decimal Amount) EvaluateRevenueBasis(
        RootCandidate root,
        ActiveContractInfo? contract,
        RequestFulfillment? progress)
    {
        if (progress is null)
        {
            return ("MissingFulfillmentEvidence", 0m);
        }

        if (!progress.TransportCompleted)
        {
            return (string.Join(", ", progress.CompletionBlockers), 0m);
        }

        if (progress.NeedsStatusReconciliation)
        {
            return ("FulfillmentStatusNeedsReconciliation", 0m);
        }

        if (progress.RootRequestId != root.Id)
        {
            return ("FulfillmentRootMismatch", 0m);
        }

        if (root.FrameworkAgreementId is long agreementId)
        {
            if (!progress.FrameworkSettlementReady
                || progress.FrameworkAgreementId != agreementId
                || progress.CurrentContractId != null
                || root.AgreedTotalAmount is not > 0
                || progress.AgreedTotalAmount != root.AgreedTotalAmount)
            {
                return ("FrameworkAgreementNeedsReview", 0m);
            }

            return (null, root.AgreedTotalAmount.Value);
        }

        if (contract is null)
        {
            return ("MissingCurrentActiveContract", 0m);
        }

        if (!progress.CurrentContractActive)
        {
            return ("CurrentContractNeedsReview", 0m);
        }

        if (progress.CurrentContractId != contract.ContractId || progress.FrameworkAgreementId != null)
        {
            return ("CurrentContractMismatch", 0m);
        }

        return (null, contract.TotalAmount);
    }

    private static (decimal? Difference, string? Reason) ComputeRevenueLessPayroll(
        NormalizedReportQuery query,
        ReportRecognizedRevenue revenue,
        ReportPayrollSummary payroll,
        bool isEvidenceUnavailable)
    {
        if (isEvidenceUnavailable)
        {
            return (null, "Thiếu bằng chứng hoàn tất vận chuyển từ cơ sở dữ liệu PostgreSQL.");
        }

        if (!query.IsWholeCalendarMonthRange)
        {
            return (null, "Chênh lệch chỉ tính khi chọn trọn tháng dương lịch (từ ngày 1 đến ngày cuối tháng).");
        }

        if (query.OrderChannel != ReportFilterConstants.ChannelAll)
        {
            return (null, "Chi phí lương tài xế không phân bổ theo kênh đơn; chỉ tính chênh lệch khi chọn Tất cả kênh.");
        }

        if (!payroll.IsCoverageComplete || !payroll.FinalizedTotalVnd.HasValue)
        {
            return (null, "Bảng lương tài xế trong kỳ chưa chốt đầy đủ hoặc có phiếu lương lỗi dữ liệu.");
        }

        if (!revenue.IsComplete)
        {
            return (null, "Doanh thu ghi nhận còn mục loại trừ hoặc chưa xác định được kỳ hoàn tất.");
        }

        return (revenue.KnownAmountVnd - payroll.FinalizedTotalVnd.Value, null);
    }

    private static CustomerAccumulator GetOrCreateCustomer(
        Dictionary<long, CustomerAccumulator> map,
        long customerId)
    {
        if (!map.TryGetValue(customerId, out var stats))
        {
            stats = new CustomerAccumulator();
            map[customerId] = stats;
        }

        return stats;
    }

    private sealed record RootCandidate(
        long Id,
        long CustomerId,
        long? FrameworkAgreementId,
        decimal? AgreedTotalAmount,
        DateTimeOffset? RequestedDeliveryAt);

    private sealed record ActiveContractInfo(
        long RootRequestId,
        long ContractId,
        decimal TotalAmount);

    private sealed class PeriodAccumulator(ReportBucket bucket)
    {
        public int CompletedRequestCount { get; set; }
        public decimal RecognizedRevenueVnd { get; set; }
        public decimal CashCollectedVnd { get; set; }

        public ReportPeriodPoint ToPoint() => new(
            bucket.BucketStart,
            bucket.BucketEnd,
            bucket.Label,
            CompletedRequestCount,
            RecognizedRevenueVnd,
            CashCollectedVnd);
    }

    private sealed class CustomerAccumulator
    {
        public int CompletedRequestCount { get; set; }
        public decimal RecognizedRevenueVnd { get; set; }
        public int EvaluatedDeliveryCount { get; set; }
        public int OnTimeDeliveryCount { get; set; }
        public bool HasStandardOrders { get; set; }
        public bool HasRegularOrders { get; set; }
    }
}
