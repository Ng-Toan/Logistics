using System.Data;
using System.Data.Common;
using System.Text.Json;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Logistics.Infrastructure.Reports;

public sealed record CashReceiptRow(
    long PaymentTransactionId,
    DateTimeOffset PaidAt,
    long? CustomerId,
    string Channel,
    string Purpose,
    string Provider,
    decimal AmountVnd);

public sealed record CashReadResult(
    ReportCashCollected Summary,
    IReadOnlyList<CashReceiptRow> Receipts);

public sealed record OperationsReadResult(
    ReportTripCohort TripCohort,
    ReportIncidentCohort IncidentCohort,
    IReadOnlyList<ReportDriverOperationsRow> DriverOperations);

public sealed class AdoNetReportReader(LogisticsDbContext db)
{
    private static readonly (string Key, string Label)[] TripStatusDefinitions =
    [
        ("WAITING_ASSIGNMENT", "Chờ phân công"),
        ("ASSIGNED", "Đã phân công"),
        ("IN_PROGRESS", "Đang thực hiện"),
        ("PAUSED", "Tạm dừng"),
        ("AWAITING_RECONCILIATION", "Chờ đối soát"),
        ("COMPLETED", "Hoàn thành"),
        ("FAILED", "Thất bại"),
        ("CANCELLED", "Đã hủy")
    ];

    private static readonly (string Key, string Label)[] IncidentTypeDefinitions =
    [
        ("TRAFFIC", "Ùn tắc giao thông"),
        ("ACCIDENT", "Tai nạn"),
        ("VEHICLE_BREAKDOWN", "Hỏng xe"),
        ("DELIVERY_FAILED", "Giao hàng thất bại"),
        ("STOP_ISSUE", "Sự cố tại điểm dừng"),
        ("OTHER", "Khác")
    ];

    private static readonly (string Key, string Label)[] IncidentStatusDefinitions =
    [
        ("OPEN", "Mới báo"),
        ("IN_PROGRESS", "Đang xử lý"),
        ("RESOLVED", "Đã giải quyết")
    ];

    private static readonly (string Key, string Label)[] ContinuationDefinitions =
    [
        ("CAN_CONTINUE", "Có thể tiếp tục"),
        ("CANNOT_CONTINUE", "Không thể tiếp tục"),
        ("UNKNOWN", "Chưa rõ"),
        ("UNSPECIFIED", "Không ghi nhận")
    ];

    public async Task<CashReadResult> ReadCashCollectedAsync(
        NormalizedReportQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsNpgsql())
        {
            return await ReadCashFallbackAsync(query, cancellationToken);
        }

        var (connection, transaction) = GetNpgsqlContext();
        const string sql = """
            WITH qualifying AS (
                SELECT p.payment_transaction_id,
                       p.contract_id,
                       p.request_id,
                       p.purpose,
                       p.provider,
                       p.paid_at,
                       p.paid_amount
                FROM public.payment_transactions p
                WHERE p.paid_at >= @start_utc
                  AND p.paid_at < @end_utc
                  AND p.status = 'SUCCESS'
                  AND p.amount_comparison_status = 'EXACT'
                  AND p.paid_amount = p.expected_amount
                  AND p.paid_amount > 0
                  AND (
                      (p.provider = 'MANUAL' AND p.confirmed_by_account_id IS NOT NULL)
                      OR NULLIF(btrim(p.provider_reference), '') IS NOT NULL
                  )
            )
            SELECT q.payment_transaction_id,
                   q.paid_at,
                   r.customer_id,
                   CASE
                       WHEN r.request_id IS NULL THEN 'UNATTRIBUTED'
                       WHEN r.framework_agreement_id IS NOT NULL THEN 'UNATTRIBUTED'
                       ELSE 'STANDARD'
                   END AS channel,
                   CASE
                       WHEN r.request_id IS NULL THEN 'MissingContractOrRequest'
                       WHEN r.framework_agreement_id IS NOT NULL THEN 'ContractLinkedToFrameworkRequest'
                       ELSE NULL
                   END AS issue_reason,
                   q.purpose,
                   q.provider,
                   q.paid_amount
            FROM qualifying q
            LEFT JOIN public.contracts c ON c.contract_id = q.contract_id
            LEFT JOIN public.transport_requests r ON r.request_id = c.request_id
            WHERE q.contract_id IS NOT NULL

            UNION ALL

            SELECT q.payment_transaction_id,
                   q.paid_at,
                   r.customer_id,
                   CASE
                       WHEN r.request_id IS NULL THEN 'UNATTRIBUTED'
                       WHEN r.framework_agreement_id IS NULL THEN 'UNATTRIBUTED'
                       ELSE 'REGULAR'
                   END AS channel,
                   CASE
                       WHEN r.request_id IS NULL THEN 'MissingRegularRequest'
                       WHEN r.framework_agreement_id IS NULL THEN 'DirectFinalPaymentWithoutFramework'
                       ELSE NULL
                   END AS issue_reason,
                   q.purpose,
                   q.provider,
                   q.paid_amount
            FROM qualifying q
            LEFT JOIN public.transport_requests r ON r.request_id = q.request_id
            WHERE q.contract_id IS NULL
              AND q.request_id IS NOT NULL
              AND q.purpose = 'FINAL_PAYMENT'

            UNION ALL

            SELECT q.payment_transaction_id,
                   q.paid_at,
                   NULL::bigint AS customer_id,
                   'UNATTRIBUTED' AS channel,
                   'UnsupportedPaymentTarget' AS issue_reason,
                   q.purpose,
                   q.provider,
                   q.paid_amount
            FROM qualifying q
            WHERE q.contract_id IS NULL
              AND NOT (q.request_id IS NOT NULL AND q.purpose = 'FINAL_PAYMENT')

            ORDER BY payment_transaction_id;
            """;

        var rows = new List<CashReceiptRow>();
        var issues = new List<ReportCashAttributionIssue>();

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("@start_utc", NpgsqlDbType.TimestampTz) { Value = query.StartUtc });
        command.Parameters.Add(new NpgsqlParameter("@end_utc", NpgsqlDbType.TimestampTz) { Value = query.EndExclusiveUtc });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var paidAt = reader.GetFieldValue<DateTimeOffset>(1);
            long? customerId = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            var channel = reader.GetString(3);
            var issueReason = reader.IsDBNull(4) ? null : reader.GetString(4);
            var purpose = reader.GetString(5);
            var provider = reader.GetString(6);
            var amount = reader.GetDecimal(7);

            if (!MatchesChannel(query.OrderChannel, channel))
            {
                continue;
            }

            rows.Add(new CashReceiptRow(id, paidAt, customerId, channel, purpose, provider, amount));
            if (issueReason is not null)
            {
                issues.Add(new ReportCashAttributionIssue(id, issueReason, amount));
            }
        }

        return BuildCashResult(rows, issues);
    }

    public async Task<ReportPayrollSummary> ReadPayrollAsync(
        NormalizedReportQuery query,
        CancellationToken cancellationToken = default)
    {
        var includedMonths = BuildIncludedMonths(query.FromDate, query.ToDate);
        if (!db.Database.IsNpgsql())
        {
            return new ReportPayrollSummary(
                FinalizedTotalVnd: null,
                FinalizedKnownAmountVnd: 0m,
                BaseKnownVnd: 0m,
                SupplementsKnownVnd: 0m,
                IncludedMonths: includedMonths,
                ExpectedDriverMonthCount: 0,
                MissingOrNewCount: 0,
                DraftCount: 0,
                ApprovedCount: 0,
                PaidCount: 0,
                InvalidStatementsCount: 0,
                IsCoverageComplete: false,
                BasisNote: "Cần PostgreSQL để đọc bảng lương tài xế (LOG-37).");
        }

        var (connection, transaction) = GetNpgsqlContext();
        var firstMonth = includedMonths[0];
        var afterLastMonth = includedMonths[^1].AddMonths(1);

        var drivers = new List<(long DriverId, DateOnly? HiredAt, DateOnly? TerminatedAt)>();
        const string driversSql = """
            SELECT driver_id, hired_at, terminated_at
            FROM public.drivers
            ORDER BY driver_id;
            """;

        await using (var driversCommand = new NpgsqlCommand(driversSql, connection, transaction))
        await using (var driversReader = await driversCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await driversReader.ReadAsync(cancellationToken))
            {
                var driverId = driversReader.GetInt64(0);
                DateOnly? hiredAt = driversReader.IsDBNull(1) ? null : driversReader.GetFieldValue<DateOnly>(1);
                DateOnly? terminatedAt = driversReader.IsDBNull(2) ? null : driversReader.GetFieldValue<DateOnly>(2);
                drivers.Add((driverId, hiredAt, terminatedAt));
            }
        }

        const string payrollSql = """
            WITH period_statements AS (
                SELECT s.statement_id,
                       s.driver_id,
                       s.month_start,
                       s.status,
                       (s.snapshot -> 'Amounts' -> 'GrossVnd')::text AS gross_json
                FROM public.driver_payroll_statements s
                WHERE s.month_start >= @first_month
                  AND s.month_start < @after_last_month
            ),
            supplements AS (
                SELECT sup.statement_id, SUM(sup.amount_vnd) AS supplement_vnd
                FROM public.driver_payroll_supplements sup
                JOIN period_statements ps ON ps.statement_id = sup.statement_id
                GROUP BY sup.statement_id
            )
            SELECT ps.statement_id,
                   ps.driver_id,
                   ps.month_start,
                   ps.status,
                   ps.gross_json,
                   COALESCE(x.supplement_vnd, 0) AS supplement_vnd
            FROM period_statements ps
            LEFT JOIN supplements x USING (statement_id)
            ORDER BY ps.month_start, ps.driver_id, ps.statement_id;
            """;

        var statements = new Dictionary<(long DriverId, DateOnly MonthStart), string>();
        decimal baseKnown = 0m;
        decimal supplementsKnown = 0m;
        int approvedCount = 0;
        int paidCount = 0;
        int invalidCount = 0;

        await using (var payrollCommand = new NpgsqlCommand(payrollSql, connection, transaction))
        {
            payrollCommand.Parameters.Add(new NpgsqlParameter("@first_month", NpgsqlDbType.Date) { Value = firstMonth });
            payrollCommand.Parameters.Add(new NpgsqlParameter("@after_last_month", NpgsqlDbType.Date) { Value = afterLastMonth });

            await using var payrollReader = await payrollCommand.ExecuteReaderAsync(cancellationToken);
            while (await payrollReader.ReadAsync(cancellationToken))
            {
                var driverId = payrollReader.GetInt64(1);
                var monthStart = payrollReader.GetFieldValue<DateOnly>(2);
                var status = payrollReader.GetString(3);
                string? grossJson = payrollReader.IsDBNull(4) ? null : payrollReader.GetString(4);
                var supplementVnd = payrollReader.GetDecimal(5);

                statements[(driverId, monthStart)] = status;

                if (status is "APPROVED" or "PAID")
                {
                    if (status == "APPROVED")
                    {
                        approvedCount++;
                    }
                    else
                    {
                        paidCount++;
                    }

                    supplementsKnown += supplementVnd;

                    if (TryParseNonNegativeWholeVnd(grossJson, out var grossVnd))
                    {
                        baseKnown += grossVnd;
                    }
                    else
                    {
                        invalidCount++;
                    }
                }
            }
        }

        int expectedDriverMonths = 0;
        int missingOrNewCount = 0;
        int draftCount = 0;

        foreach (var monthStart in includedMonths)
        {
            var monthEnd = new DateOnly(monthStart.Year, monthStart.Month, DateTime.DaysInMonth(monthStart.Year, monthStart.Month));
            foreach (var (driverId, hiredAt, terminatedAt) in drivers)
            {
                var employedInMonth =
                    (hiredAt is null || hiredAt.Value <= monthEnd)
                    && (terminatedAt is null || terminatedAt.Value >= monthStart);

                if (!employedInMonth)
                {
                    continue;
                }

                expectedDriverMonths++;
                if (!statements.TryGetValue((driverId, monthStart), out var status))
                {
                    missingOrNewCount++;
                }
                else if (status == "DRAFT")
                {
                    draftCount++;
                }
            }
        }

        // Also count DRAFT statements that fall outside current employment boundaries.
        var accountedDrafts = 0;
        foreach (var monthStart in includedMonths)
        {
            var monthEnd = new DateOnly(monthStart.Year, monthStart.Month, DateTime.DaysInMonth(monthStart.Year, monthStart.Month));
            foreach (var (driverId, hiredAt, terminatedAt) in drivers)
            {
                if ((hiredAt is null || hiredAt.Value <= monthEnd)
                    && (terminatedAt is null || terminatedAt.Value >= monthStart)
                    && statements.TryGetValue((driverId, monthStart), out var s)
                    && s == "DRAFT")
                {
                    accountedDrafts++;
                }
            }
        }

        var extraDrafts = statements.Values.Count(s => s == "DRAFT") - accountedDrafts;
        if (extraDrafts > 0)
        {
            draftCount += extraDrafts;
        }

        var finalizedKnown = baseKnown + supplementsKnown;
        var isCoverageComplete =
            missingOrNewCount == 0
            && draftCount == 0
            && invalidCount == 0;
        decimal? finalizedTotal = isCoverageComplete ? finalizedKnown : null;

        return new ReportPayrollSummary(
            FinalizedTotalVnd: finalizedTotal,
            FinalizedKnownAmountVnd: finalizedKnown,
            BaseKnownVnd: baseKnown,
            SupplementsKnownVnd: supplementsKnown,
            IncludedMonths: includedMonths,
            ExpectedDriverMonthCount: expectedDriverMonths,
            MissingOrNewCount: missingOrNewCount,
            DraftCount: draftCount,
            ApprovedCount: approvedCount,
            PaidCount: paidCount,
            InvalidStatementsCount: invalidCount,
            IsCoverageComplete: isCoverageComplete,
            BasisNote: ReportFilterConstants.PayrollBasisNote);
    }

    public async Task<OperationsReadResult> ReadOperationsAsync(
        NormalizedReportQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsNpgsql())
        {
            return await ReadOperationsFallbackAsync(query, cancellationToken);
        }

        var (connection, transaction) = GetNpgsqlContext();

        var tripStatusCounts = TripStatusDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var driverAccumulator = new Dictionary<long, DriverOpsAccumulator>();
        var unassignedTrips = new DriverOpsAccumulator(null, "UNASSIGNED", "Chưa phân công");
        int totalTrips = 0;

        const string tripsSql = """
            WITH RECURSIVE period_trips AS (
                SELECT t.trip_id, t.request_id, t.status, t.current_driver_id
                FROM public.trips t
                WHERE t.planned_start_at >= @start_utc
                  AND t.planned_start_at < @end_utc
                  AND (@driver_id IS NULL OR t.current_driver_id = @driver_id)
            ),
            lineage AS (
                SELECT r.request_id AS leaf_request_id,
                       r.request_id AS current_id,
                       r.parent_request_id,
                       r.framework_agreement_id,
                       (r.deleted_at IS NOT NULL) AS any_deleted,
                       ARRAY[r.request_id] AS path
                FROM public.transport_requests r
                WHERE r.request_id IN (SELECT DISTINCT request_id FROM period_trips)
                UNION ALL
                SELECT l.leaf_request_id,
                       p.request_id AS current_id,
                       p.parent_request_id,
                       p.framework_agreement_id,
                       (l.any_deleted OR p.deleted_at IS NOT NULL) AS any_deleted,
                       l.path || p.request_id
                FROM lineage l
                JOIN public.transport_requests p ON p.request_id = l.parent_request_id
                WHERE NOT (p.request_id = ANY(l.path))
            ),
            request_roots AS (
                SELECT l.leaf_request_id AS request_id,
                       l.framework_agreement_id
                FROM lineage l
                WHERE l.parent_request_id IS NULL
                  AND NOT l.any_deleted
            )
            SELECT t.status,
                   t.current_driver_id,
                   d.driver_code,
                   d.full_name,
                   COUNT(*)::int AS trip_count
            FROM period_trips t
            JOIN request_roots r ON r.request_id = t.request_id
            LEFT JOIN public.drivers d ON d.driver_id = t.current_driver_id
            WHERE (
                @order_channel = 'ALL'
                OR (@order_channel = 'STANDARD' AND r.framework_agreement_id IS NULL)
                OR (@order_channel = 'REGULAR' AND r.framework_agreement_id IS NOT NULL)
            )
            GROUP BY t.status, t.current_driver_id, d.driver_code, d.full_name;
            """;

        await using (var tripsCommand = new NpgsqlCommand(tripsSql, connection, transaction))
        {
            AddCohortParameters(tripsCommand, query);
            await using var reader = await tripsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var status = reader.GetString(0);
                long? driverId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                var driverCode = reader.IsDBNull(2) ? "UNASSIGNED" : reader.GetString(2);
                var driverName = reader.IsDBNull(3) ? "Không rõ tài xế" : reader.GetString(3);
                var count = reader.GetInt32(4);

                totalTrips += count;
                tripStatusCounts[status] = tripStatusCounts.GetValueOrDefault(status) + count;

                var acc = driverId.HasValue
                    ? GetOrCreateDriver(driverAccumulator, driverId.Value, driverCode, driverName)
                    : unassignedTrips;

                acc.TotalTrips += count;
                switch (status)
                {
                    case "COMPLETED":
                        acc.CompletedTrips += count;
                        break;
                    case "FAILED":
                        acc.FailedTrips += count;
                        break;
                    case "CANCELLED":
                        acc.CancelledTrips += count;
                        break;
                    default:
                        acc.ActiveOrPendingTrips += count;
                        break;
                }
            }
        }

        var incidentTypeCounts = IncidentTypeDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var incidentStatusCounts = IncidentStatusDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var continuationCounts = ContinuationDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        int totalIncidents = 0;
        int unknownDriverIncidents = 0;

        const string incidentsSql = """
            WITH RECURSIVE period_incidents AS (
                SELECT i.incident_type,
                       i.status,
                       COALESCE(i.continuation_status, 'UNSPECIFIED') AS continuation_key,
                       i.related_driver_id,
                       t.request_id
                FROM public.incidents i
                JOIN public.trips t ON t.trip_id = i.trip_id
                WHERE i.reported_at >= @start_utc
                  AND i.reported_at < @end_utc
                  AND (@driver_id IS NULL OR i.related_driver_id = @driver_id)
            ),
            lineage AS (
                SELECT r.request_id AS leaf_request_id,
                       r.request_id AS current_id,
                       r.parent_request_id,
                       r.framework_agreement_id,
                       (r.deleted_at IS NOT NULL) AS any_deleted,
                       ARRAY[r.request_id] AS path
                FROM public.transport_requests r
                WHERE r.request_id IN (SELECT DISTINCT request_id FROM period_incidents)
                UNION ALL
                SELECT l.leaf_request_id,
                       p.request_id AS current_id,
                       p.parent_request_id,
                       p.framework_agreement_id,
                       (l.any_deleted OR p.deleted_at IS NOT NULL) AS any_deleted,
                       l.path || p.request_id
                FROM lineage l
                JOIN public.transport_requests p ON p.request_id = l.parent_request_id
                WHERE NOT (p.request_id = ANY(l.path))
            ),
            request_roots AS (
                SELECT l.leaf_request_id AS request_id,
                       l.framework_agreement_id
                FROM lineage l
                WHERE l.parent_request_id IS NULL
                  AND NOT l.any_deleted
            )
            SELECT i.incident_type,
                   i.status,
                   i.continuation_key,
                   i.related_driver_id,
                   d.driver_code,
                   d.full_name,
                   COUNT(*)::int AS incident_count
            FROM period_incidents i
            JOIN request_roots r ON r.request_id = i.request_id
            LEFT JOIN public.drivers d ON d.driver_id = i.related_driver_id
            WHERE (
                @order_channel = 'ALL'
                OR (@order_channel = 'STANDARD' AND r.framework_agreement_id IS NULL)
                OR (@order_channel = 'REGULAR' AND r.framework_agreement_id IS NOT NULL)
            )
            GROUP BY i.incident_type, i.status, i.continuation_key,
                     i.related_driver_id, d.driver_code, d.full_name;
            """;

        await using (var incidentsCommand = new NpgsqlCommand(incidentsSql, connection, transaction))
        {
            AddCohortParameters(incidentsCommand, query);
            await using var reader = await incidentsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var incidentType = reader.GetString(0);
                var incidentStatus = reader.GetString(1);
                var continuationKey = reader.GetString(2);
                long? driverId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                var driverCode = reader.IsDBNull(4) ? "UNKNOWN" : reader.GetString(4);
                var driverName = reader.IsDBNull(5) ? "Không rõ tài xế" : reader.GetString(5);
                var count = reader.GetInt32(6);

                totalIncidents += count;
                incidentTypeCounts[incidentType] = incidentTypeCounts.GetValueOrDefault(incidentType) + count;
                incidentStatusCounts[incidentStatus] = incidentStatusCounts.GetValueOrDefault(incidentStatus) + count;
                continuationCounts[continuationKey] = continuationCounts.GetValueOrDefault(continuationKey) + count;

                var acc = driverId.HasValue
                    ? GetOrCreateDriver(driverAccumulator, driverId.Value, driverCode, driverName)
                    : unassignedTrips;

                if (!driverId.HasValue)
                {
                    unknownDriverIncidents += count;
                }

                acc.IncidentCount += count;
                if (continuationKey == "CANNOT_CONTINUE")
                {
                    acc.CannotContinueIncidentCount += count;
                }
            }
        }

        return BuildOperationsResult(
            totalTrips,
            unassignedTrips.TotalTrips,
            tripStatusCounts,
            totalIncidents,
            unknownDriverIncidents,
            incidentTypeCounts,
            incidentStatusCounts,
            continuationCounts,
            driverAccumulator,
            unassignedTrips);
    }

    internal static bool TryParseNonNegativeWholeVnd(string? jsonText, out decimal amount)
    {
        amount = 0m;
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(jsonText);
            if (document.RootElement.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (!document.RootElement.TryGetDecimal(out var value))
            {
                return false;
            }

            if (value < 0m || decimal.Truncate(value) != value)
            {
                return false;
            }

            amount = value;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException)
        {
            return false;
        }
    }

    private (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) GetNpgsqlContext()
    {
        var dbConnection = db.Database.GetDbConnection();
        if (dbConnection is not NpgsqlConnection npgsqlConnection)
        {
            throw new InvalidOperationException("Expected an NpgsqlConnection for PostgreSQL report queries.");
        }

        if (npgsqlConnection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("Report read transaction connection must be open before executing ADO.NET queries.");
        }

        var dbTransaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return (npgsqlConnection, dbTransaction as NpgsqlTransaction);
    }

    private static void AddCohortParameters(NpgsqlCommand command, NormalizedReportQuery query)
    {
        command.Parameters.Add(new NpgsqlParameter("@start_utc", NpgsqlDbType.TimestampTz) { Value = query.StartUtc });
        command.Parameters.Add(new NpgsqlParameter("@end_utc", NpgsqlDbType.TimestampTz) { Value = query.EndExclusiveUtc });
        command.Parameters.Add(new NpgsqlParameter("@order_channel", NpgsqlDbType.Text) { Value = query.OrderChannel });
        command.Parameters.Add(new NpgsqlParameter("@driver_id", NpgsqlDbType.Bigint)
        {
            Value = query.OperationsDriverId.HasValue ? query.OperationsDriverId.Value : DBNull.Value
        });
    }

    private static bool MatchesChannel(string filterChannel, string rowChannel) =>
        filterChannel == ReportFilterConstants.ChannelAll
        || string.Equals(filterChannel, rowChannel, StringComparison.Ordinal);

    private static DateOnly[] BuildIncludedMonths(DateOnly fromDate, DateOnly toDate)
    {
        var current = new DateOnly(fromDate.Year, fromDate.Month, 1);
        var last = new DateOnly(toDate.Year, toDate.Month, 1);
        var months = new List<DateOnly>();

        while (current <= last)
        {
            months.Add(current);
            current = current.AddMonths(1);
        }

        return months.ToArray();
    }

    private static DriverOpsAccumulator GetOrCreateDriver(
        Dictionary<long, DriverOpsAccumulator> map,
        long driverId,
        string code,
        string name)
    {
        if (!map.TryGetValue(driverId, out var acc))
        {
            acc = new DriverOpsAccumulator(driverId, code, name);
            map[driverId] = acc;
        }

        return acc;
    }

    private static CashReadResult BuildCashResult(
        List<CashReceiptRow> rows,
        List<ReportCashAttributionIssue> issues)
    {
        decimal standard = 0m;
        decimal regular = 0m;
        decimal unattributed = 0m;

        var byPurpose = new Dictionary<string, (decimal Amount, int Count)>(StringComparer.Ordinal);
        var byProvider = new Dictionary<string, (decimal Amount, int Count)>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            switch (row.Channel)
            {
                case ReportFilterConstants.ChannelStandard:
                    standard += row.AmountVnd;
                    break;
                case ReportFilterConstants.ChannelRegular:
                    regular += row.AmountVnd;
                    break;
                default:
                    unattributed += row.AmountVnd;
                    break;
            }

            var purposeEntry = byPurpose.GetValueOrDefault(row.Purpose);
            byPurpose[row.Purpose] = (purposeEntry.Amount + row.AmountVnd, purposeEntry.Count + 1);

            var providerEntry = byProvider.GetValueOrDefault(row.Provider);
            byProvider[row.Provider] = (providerEntry.Amount + row.AmountVnd, providerEntry.Count + 1);
        }

        var purposeBuckets = byPurpose
            .OrderByDescending(p => p.Value.Amount)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new ReportAmountBucket(p.Key, FormatPurposeLabel(p.Key), p.Value.Amount, p.Value.Count))
            .ToArray();

        var providerBuckets = byProvider
            .OrderByDescending(p => p.Value.Amount)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new ReportAmountBucket(p.Key, FormatProviderLabel(p.Key), p.Value.Amount, p.Value.Count))
            .ToArray();

        var summary = new ReportCashCollected(
            TotalVnd: standard + regular + unattributed,
            StandardVnd: standard,
            RegularVnd: regular,
            UnattributedVnd: unattributed,
            TransactionCount: rows.Count,
            ByPurpose: purposeBuckets,
            ByProvider: providerBuckets,
            AttributionIssues: issues);

        return new CashReadResult(summary, rows);
    }

    private static OperationsReadResult BuildOperationsResult(
        int totalTrips,
        int unassignedTripsCount,
        Dictionary<string, int> tripStatusCounts,
        int totalIncidents,
        int unknownDriverIncidents,
        Dictionary<string, int> incidentTypeCounts,
        Dictionary<string, int> incidentStatusCounts,
        Dictionary<string, int> continuationCounts,
        Dictionary<long, DriverOpsAccumulator> driverAccumulator,
        DriverOpsAccumulator unassignedRow)
    {
        var tripBuckets = TripStatusDefinitions
            .Select(d => new ReportStatusCount(d.Key, d.Label, tripStatusCounts.GetValueOrDefault(d.Key)))
            .ToArray();

        var incidentTypes = IncidentTypeDefinitions
            .Select(d => new ReportStatusCount(d.Key, d.Label, incidentTypeCounts.GetValueOrDefault(d.Key)))
            .ToArray();

        var incidentStatuses = IncidentStatusDefinitions
            .Select(d => new ReportStatusCount(d.Key, d.Label, incidentStatusCounts.GetValueOrDefault(d.Key)))
            .ToArray();

        var continuations = ContinuationDefinitions
            .Select(d => new ReportStatusCount(d.Key, d.Label, continuationCounts.GetValueOrDefault(d.Key)))
            .ToArray();

        var driverRows = driverAccumulator.Values
            .OrderByDescending(d => d.CompletedTrips)
            .ThenBy(d => d.DriverId)
            .Select(d => d.ToRow())
            .ToList();

        if (unassignedRow.TotalTrips > 0 || unassignedRow.IncidentCount > 0)
        {
            driverRows.Add(new ReportDriverOperationsRow(
                DriverId: null,
                DriverCode: "UNASSIGNED",
                DriverName: "Chưa phân công / Không rõ",
                TotalTrips: unassignedRow.TotalTrips,
                CompletedTrips: unassignedRow.CompletedTrips,
                FailedTrips: unassignedRow.FailedTrips,
                CancelledTrips: unassignedRow.CancelledTrips,
                ActiveOrPendingTrips: unassignedRow.ActiveOrPendingTrips,
                IncidentCount: unassignedRow.IncidentCount,
                CannotContinueIncidentCount: unassignedRow.CannotContinueIncidentCount));
        }

        return new OperationsReadResult(
            new ReportTripCohort(ReportFilterConstants.TripCohortLabel, totalTrips, unassignedTripsCount, tripBuckets),
            new ReportIncidentCohort(
                ReportFilterConstants.IncidentCohortLabel,
                totalIncidents,
                unknownDriverIncidents,
                incidentTypes,
                incidentStatuses,
                continuations),
            driverRows);
    }

    private async Task<CashReadResult> ReadCashFallbackAsync(
        NormalizedReportQuery query,
        CancellationToken cancellationToken)
    {
        var payments = await db.PaymentTransactions
            .AsNoTracking()
            .Where(p =>
                p.PaidAt != null
                && p.PaidAt >= query.StartUtc
                && p.PaidAt < query.EndExclusiveUtc
                && p.Status == PaymentStatus.Success
                && p.AmountComparisonStatus == AmountComparisonStatus.Exact
                && p.PaidAmount != null
                && p.PaidAmount == p.ExpectedAmount
                && p.PaidAmount > 0
                && ((p.Provider == "MANUAL" && p.ConfirmedByAccountId != null)
                    || (p.ProviderReference != null && p.ProviderReference.Trim() != string.Empty)))
            .OrderBy(p => p.Id)
            .ToArrayAsync(cancellationToken);

        var contractIds = payments.Where(p => p.ContractId != null).Select(p => p.ContractId!.Value).Distinct().ToArray();
        var contracts = contractIds.Length == 0
            ? new Dictionary<long, long>()
            : await db.Contracts.AsNoTracking()
                .Where(c => contractIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.RequestId, cancellationToken);

        var directRequestIds = payments.Where(p => p.ContractId == null && p.RequestId != null).Select(p => p.RequestId!.Value).ToArray();
        var allRequestIds = contracts.Values.Concat(directRequestIds).Distinct().ToArray();
        var requests = allRequestIds.Length == 0
            ? new Dictionary<long, (long CustomerId, long? FrameworkAgreementId)>()
            : await db.TransportRequests.AsNoTracking()
                .Where(r => allRequestIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => (r.CustomerId, r.FrameworkAgreementId), cancellationToken);

        var rows = new List<CashReceiptRow>();
        var issues = new List<ReportCashAttributionIssue>();

        foreach (var p in payments)
        {
            string channel;
            string? issue = null;
            long? customerId = null;

            if (p.ContractId is long contractId)
            {
                if (!contracts.TryGetValue(contractId, out var reqId) || !requests.TryGetValue(reqId, out var req))
                {
                    channel = "UNATTRIBUTED";
                    issue = "MissingContractOrRequest";
                }
                else if (req.FrameworkAgreementId != null)
                {
                    channel = "UNATTRIBUTED";
                    issue = "ContractLinkedToFrameworkRequest";
                    customerId = req.CustomerId;
                }
                else
                {
                    channel = ReportFilterConstants.ChannelStandard;
                    customerId = req.CustomerId;
                }
            }
            else if (p.RequestId is long reqId && p.Purpose == PaymentPurpose.FinalPayment)
            {
                if (!requests.TryGetValue(reqId, out var req))
                {
                    channel = "UNATTRIBUTED";
                    issue = "MissingRegularRequest";
                }
                else if (req.FrameworkAgreementId == null)
                {
                    channel = "UNATTRIBUTED";
                    issue = "DirectFinalPaymentWithoutFramework";
                    customerId = req.CustomerId;
                }
                else
                {
                    channel = ReportFilterConstants.ChannelRegular;
                    customerId = req.CustomerId;
                }
            }
            else
            {
                channel = "UNATTRIBUTED";
                issue = "UnsupportedPaymentTarget";
            }

            if (!MatchesChannel(query.OrderChannel, channel))
            {
                continue;
            }

            var amount = p.PaidAmount!.Value;
            var purpose = ToUpperSnake(p.Purpose);
            rows.Add(new CashReceiptRow(p.Id, p.PaidAt!.Value, customerId, channel, purpose, p.Provider, amount));
            if (issue is not null)
            {
                issues.Add(new ReportCashAttributionIssue(p.Id, issue, amount));
            }
        }

        return BuildCashResult(rows, issues);
    }

    private async Task<OperationsReadResult> ReadOperationsFallbackAsync(
        NormalizedReportQuery query,
        CancellationToken cancellationToken)
    {
        var drivers = await db.Drivers
            .AsNoTracking()
            .ToDictionaryAsync(d => d.Id, d => (d.DriverCode, d.FullName), cancellationToken);

        var trips = await db.Trips
            .AsNoTracking()
            .Where(t => t.PlannedStartAt >= query.StartUtc && t.PlannedStartAt < query.EndExclusiveUtc)
            .Select(t => new { t.Id, t.RequestId, t.Status, t.CurrentDriverId })
            .ToArrayAsync(cancellationToken);

        var incidents = await db.Incidents
            .AsNoTracking()
            .Where(i => i.ReportedAt >= query.StartUtc && i.ReportedAt < query.EndExclusiveUtc)
            .Select(i => new { i.TripId, i.IncidentType, i.Status, i.ContinuationStatus, i.RelatedDriverId })
            .ToArrayAsync(cancellationToken);

        var incidentTripIds = incidents.Select(i => i.TripId).Distinct().ToArray();
        var tripRequestMap = trips.ToDictionary(t => t.Id, t => t.RequestId);
        var missingTripIds = incidentTripIds.Where(id => !tripRequestMap.ContainsKey(id)).ToArray();
        if (missingTripIds.Length > 0)
        {
            var extra = await db.Trips.AsNoTracking()
                .Where(t => missingTripIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.RequestId, cancellationToken);
            foreach (var pair in extra)
            {
                tripRequestMap[pair.Key] = pair.Value;
            }
        }

        var allRequests = await db.TransportRequests.AsNoTracking()
            .Select(r => new { r.Id, r.ParentRequestId, r.FrameworkAgreementId, r.DeletedAt })
            .ToDictionaryAsync(r => r.Id, cancellationToken);

        string? ResolveChannel(long requestId)
        {
            var visited = new HashSet<long>();
            var currentId = requestId;
            while (allRequests.TryGetValue(currentId, out var node) && visited.Add(currentId))
            {
                if (node.DeletedAt != null)
                {
                    return null;
                }

                if (node.ParentRequestId is long parentId)
                {
                    currentId = parentId;
                    continue;
                }

                return node.FrameworkAgreementId.HasValue
                    ? ReportFilterConstants.ChannelRegular
                    : ReportFilterConstants.ChannelStandard;
            }

            return null;
        }

        var requestChannels = trips.Select(t => t.RequestId).Concat(tripRequestMap.Values).Distinct()
            .ToDictionary(id => id, ResolveChannel);

        var tripStatusCounts = TripStatusDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var driverAccumulator = new Dictionary<long, DriverOpsAccumulator>();
        var unassignedTrips = new DriverOpsAccumulator(null, "UNASSIGNED", "Chưa phân công");
        int totalTrips = 0;

        foreach (var trip in trips)
        {
            if (query.OperationsDriverId.HasValue && trip.CurrentDriverId != query.OperationsDriverId.Value)
            {
                continue;
            }

            if (!requestChannels.TryGetValue(trip.RequestId, out var ch) || ch is null)
            {
                continue;
            }

            if (query.OrderChannel != ReportFilterConstants.ChannelAll && ch != query.OrderChannel)
            {
                continue;
            }

            var status = ToUpperSnake(trip.Status);
            totalTrips++;
            tripStatusCounts[status] = tripStatusCounts.GetValueOrDefault(status) + 1;

            DriverOpsAccumulator acc;
            if (trip.CurrentDriverId is long driverId)
            {
                var info = drivers.TryGetValue(driverId, out var d) ? d : ("UNKNOWN", "Không rõ tài xế");
                acc = GetOrCreateDriver(driverAccumulator, driverId, info.Item1, info.Item2);
            }
            else
            {
                acc = unassignedTrips;
            }

            acc.TotalTrips++;
            switch (status)
            {
                case "COMPLETED":
                    acc.CompletedTrips++;
                    break;
                case "FAILED":
                    acc.FailedTrips++;
                    break;
                case "CANCELLED":
                    acc.CancelledTrips++;
                    break;
                default:
                    acc.ActiveOrPendingTrips++;
                    break;
            }
        }

        var incidentTypeCounts = IncidentTypeDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var incidentStatusCounts = IncidentStatusDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        var continuationCounts = ContinuationDefinitions.ToDictionary(d => d.Key, _ => 0, StringComparer.Ordinal);
        int totalIncidents = 0;
        int unknownDriverIncidents = 0;

        foreach (var incident in incidents)
        {
            if (query.OperationsDriverId.HasValue && incident.RelatedDriverId != query.OperationsDriverId.Value)
            {
                continue;
            }

            if (!tripRequestMap.TryGetValue(incident.TripId, out var reqId)
                || !requestChannels.TryGetValue(reqId, out var ch)
                || ch is null)
            {
                continue;
            }

            if (query.OrderChannel != ReportFilterConstants.ChannelAll && ch != query.OrderChannel)
            {
                continue;
            }

            var typeKey = ToUpperSnake(incident.IncidentType);
            var statusKey = ToUpperSnake(incident.Status);
            var continuationKey = string.IsNullOrWhiteSpace(incident.ContinuationStatus)
                ? "UNSPECIFIED"
                : incident.ContinuationStatus;

            totalIncidents++;
            incidentTypeCounts[typeKey] = incidentTypeCounts.GetValueOrDefault(typeKey) + 1;
            incidentStatusCounts[statusKey] = incidentStatusCounts.GetValueOrDefault(statusKey) + 1;
            continuationCounts[continuationKey] = continuationCounts.GetValueOrDefault(continuationKey) + 1;

            DriverOpsAccumulator acc;
            if (incident.RelatedDriverId is long driverId)
            {
                var info = drivers.TryGetValue(driverId, out var d) ? d : ("UNKNOWN", "Không rõ tài xế");
                acc = GetOrCreateDriver(driverAccumulator, driverId, info.Item1, info.Item2);
            }
            else
            {
                acc = unassignedTrips;
                unknownDriverIncidents++;
            }

            acc.IncidentCount++;
            if (continuationKey == "CANNOT_CONTINUE")
            {
                acc.CannotContinueIncidentCount++;
            }
        }

        return BuildOperationsResult(
            totalTrips,
            unassignedTrips.TotalTrips,
            tripStatusCounts,
            totalIncidents,
            unknownDriverIncidents,
            incidentTypeCounts,
            incidentStatusCounts,
            continuationCounts,
            driverAccumulator,
            unassignedTrips);
    }

    private static string ToUpperSnake<TEnum>(TEnum value) where TEnum : struct, Enum
    {
        var name = value.ToString();
        var chars = new List<char>(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0)
            {
                chars.Add('_');
            }

            chars.Add(char.ToUpperInvariant(c));
        }

        return new string(chars.ToArray());
    }

    private static string FormatPurposeLabel(string purpose) => purpose switch
    {
        "DEPOSIT" => "Tiền cọc",
        "FINAL_PAYMENT" => "Thanh toán cuối",
        _ => purpose
    };

    private static string FormatProviderLabel(string provider) => provider switch
    {
        "MANUAL" => "Thủ công",
        "VNPAY_SANDBOX" => "VNPay",
        _ => provider
    };

    private sealed class DriverOpsAccumulator(long? driverId, string code, string name)
    {
        public long? DriverId { get; } = driverId;
        public string Code { get; } = code;
        public string Name { get; } = name;
        public int TotalTrips { get; set; }
        public int CompletedTrips { get; set; }
        public int FailedTrips { get; set; }
        public int CancelledTrips { get; set; }
        public int ActiveOrPendingTrips { get; set; }
        public int IncidentCount { get; set; }
        public int CannotContinueIncidentCount { get; set; }

        public ReportDriverOperationsRow ToRow() => new(
            DriverId,
            Code,
            Name,
            TotalTrips,
            CompletedTrips,
            FailedTrips,
            CancelledTrips,
            ActiveOrPendingTrips,
            IncidentCount,
            CannotContinueIncidentCount);
    }
}
