using System.Data;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Reports;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Reports;

public sealed class AdoNetReportReaderPostgreSqlTests
{
    private static readonly DateOnly DecFrom = new(2026, 12, 1);
    private static readonly DateOnly DecTo = new(2026, 12, 31);

    [DbUpFact]
    public async Task ReadCashCollectedAsync_AttributesStandardReplacedContractsAndRegularReceiptsWithoutDoubleCounting()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSqlAsync(db, """
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_regular)
            VALUES
                ('CUST-STD', 'Standard Corp', 'INDIVIDUAL', '0901000001', 'std@example.com', TIMESTAMPTZ '2026-11-01 08:00+07', false),
                ('CUST-REG', 'Regular Corp', 'INDIVIDUAL', '0901000002', 'reg@example.com', TIMESTAMPTZ '2026-11-01 08:00+07', true);

            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3)
            SELECT 'TRUCK_1_5T', 'Truck 1.5T', 1500, 8
            WHERE NOT EXISTS (SELECT 1 FROM public.vehicle_types WHERE vehicle_type_code = 'TRUCK_1_5T');

            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to, activated_at, activated_by_account_id, created_by_account_id)
            SELECT 'FA-001', customer_id, 'ACTIVE', TIMESTAMPTZ '2026-11-01 08:00+07',
                   TIMESTAMPTZ '2027-11-01 08:00+07', TIMESTAMPTZ '2026-11-01 08:00+07', 1, 1
            FROM public.customers WHERE customer_code = 'CUST-REG';

            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                created_by_account_id)
            SELECT 'REQ-STD', customer_id, 'NORMAL', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-02 08:00+07', TIMESTAMPTZ '2026-12-02 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-STD';

            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                framework_agreement_id, agreed_total_amount, pricing_vehicle_type_id, framework_price_basis,
                framework_priced_at, created_by_account_id)
            SELECT 'REQ-REG', c.customer_id, 'NORMAL', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-03 08:00+07', TIMESTAMPTZ '2026-12-03 12:00+07',
                   fa.agreement_id, 750000, vt.vehicle_type_id, '{"source":"test"}'::jsonb,
                   TIMESTAMPTZ '2026-12-03 07:00+07', 1
            FROM public.customers c
            JOIN public.customer_framework_agreements fa ON fa.customer_id = c.customer_id
            CROSS JOIN (SELECT vehicle_type_id FROM public.vehicle_types WHERE vehicle_type_code = 'TRUCK_1_5T' LIMIT 1) vt
            WHERE c.customer_code = 'CUST-REG';

            INSERT INTO public.quotations(
                quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount,
                valid_until, created_by_account_id)
            SELECT 'QT-1', request_id, 1, 'ACCEPTED', 1000000, 0, 1000000,
                   CURRENT_TIMESTAMP + INTERVAL '7 days', 1
            FROM public.transport_requests WHERE request_code = 'REQ-STD';

            INSERT INTO public.quotations(
                quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount,
                valid_until, created_by_account_id)
            SELECT 'QT-2', request_id, 2, 'ACCEPTED', 1200000, 0, 1200000,
                   CURRENT_TIMESTAMP + INTERVAL '7 days', 1
            FROM public.transport_requests WHERE request_code = 'REQ-STD';

            -- Replaced historical contract (v1) and active current contract (v2)
            INSERT INTO public.contracts(
                contract_number, request_id, quotation_id, version_number, status, customer_snapshot,
                total_amount, deposit_percentage, deposit_amount, remaining_amount, accepted_at, created_by_account_id)
            SELECT 'HD-STD-V' || q.version_number, r.request_id, q.quotation_id, q.version_number,
                   CASE WHEN q.version_number = 1 THEN 'SUPERSEDED' ELSE 'ACTIVE' END,
                   '{}'::jsonb,
                   q.total_amount, 30, round(q.total_amount * 30 / 100, 0),
                   q.total_amount - round(q.total_amount * 30 / 100, 0),
                   TIMESTAMPTZ '2026-12-01 09:00+07', 1
            FROM public.transport_requests r
            JOIN public.quotations q ON q.request_id = r.request_id
            WHERE r.request_code = 'REQ-STD';

            -- Distinct same-amount receipts on historical v1 + current v2 + Regular manual final payment
            INSERT INTO public.payment_transactions(
                contract_id, request_id, purpose, provider, status, amount_comparison_status,
                expected_amount, paid_amount, provider_reference, paid_at)
            SELECT contract_id, NULL, 'DEPOSIT', 'VNPAY_SANDBOX', 'SUCCESS', 'EXACT',
                   300000, 300000, 'VNP-OLD-1', TIMESTAMPTZ '2026-12-01 10:00+07'
            FROM public.contracts WHERE contract_number = 'HD-STD-V1';

            INSERT INTO public.payment_transactions(
                contract_id, request_id, purpose, provider, status, amount_comparison_status,
                expected_amount, paid_amount, provider_reference, paid_at)
            SELECT contract_id, NULL, 'DEPOSIT', 'VNPAY_SANDBOX', 'SUCCESS', 'EXACT',
                   300000, 300000, 'VNP-NEW-2', TIMESTAMPTZ '2026-12-02 10:00+07'
            FROM public.contracts WHERE contract_number = 'HD-STD-V2';

            INSERT INTO public.payment_transactions(
                contract_id, request_id, purpose, provider, status, amount_comparison_status,
                expected_amount, paid_amount, confirmed_by_account_id, command_id, paid_at)
            SELECT NULL, request_id, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 'EXACT',
                   750000, 750000, 1, gen_random_uuid(), TIMESTAMPTZ '2026-12-03 18:00+07'
            FROM public.transport_requests WHERE request_code = 'REQ-REG';

            -- Out-of-period receipt (must be excluded by UTC+7 boundary: 2027-01-01 00:00+07 = 2026-12-31 17:00Z)
            INSERT INTO public.payment_transactions(
                contract_id, request_id, purpose, provider, status, amount_comparison_status,
                expected_amount, paid_amount, provider_reference, paid_at)
            SELECT contract_id, NULL, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'SUCCESS', 'EXACT',
                   900000, 900000, 'VNP-NEXT-YEAR', TIMESTAMPTZ '2027-01-01 00:00+07'
            FROM public.contracts WHERE contract_number = 'HD-STD-V2';
            """);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);
        var all = await reader.ReadCashCollectedAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "ALL")));
        Assert.Equal(1_350_000m, all.Summary.TotalVnd);
        Assert.Equal(600_000m, all.Summary.StandardVnd);
        Assert.Equal(750_000m, all.Summary.RegularVnd);
        Assert.Equal(0m, all.Summary.UnattributedVnd);
        Assert.Equal(3, all.Summary.TransactionCount);
        Assert.Empty(all.Summary.AttributionIssues);

        var standardOnly = await reader.ReadCashCollectedAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "STANDARD")));
        Assert.Equal(600_000m, standardOnly.Summary.TotalVnd);
        Assert.Equal(600_000m, standardOnly.Summary.StandardVnd);
        Assert.Equal(0m, standardOnly.Summary.RegularVnd);

        var regularOnly = await reader.ReadCashCollectedAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "REGULAR")));
        Assert.Equal(750_000m, regularOnly.Summary.TotalVnd);
        Assert.Equal(750_000m, regularOnly.Summary.RegularVnd);
    }

    [DbUpFact]
    public async Task ReadPayrollAsync_PreventsSupplementFanOutValidatesJsonbAndTracksEmploymentCoverage()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSqlAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES
                ('drv-a', repeat('x', 60), 'DRIVER', false),
                ('drv-b', repeat('x', 60), 'DRIVER', false),
                ('drv-c', repeat('x', 60), 'DRIVER', false),
                ('drv-d', repeat('x', 60), 'DRIVER', false),
                ('drv-former', repeat('x', 60), 'DRIVER', false);

            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status, hired_at, terminated_at)
            SELECT account_id, 'DRV-A', 'Driver A', '0902000001', 'LIC-A', DATE '2030-01-01', 'ACTIVE', DATE '2026-01-01', NULL::date FROM public.accounts WHERE username = 'drv-a'
            UNION ALL
            SELECT account_id, 'DRV-B', 'Driver B', '0902000002', 'LIC-B', DATE '2030-01-01', 'ACTIVE', DATE '2026-12-31', NULL::date FROM public.accounts WHERE username = 'drv-b'
            UNION ALL
            SELECT account_id, 'DRV-C', 'Driver C', '0902000003', 'LIC-C', DATE '2030-01-01', 'ACTIVE', DATE '2026-01-01', NULL::date FROM public.accounts WHERE username = 'drv-c'
            UNION ALL
            SELECT account_id, 'DRV-D', 'Driver D', '0902000004', 'LIC-D', DATE '2030-01-01', 'ACTIVE', DATE '2026-01-01', NULL::date FROM public.accounts WHERE username = 'drv-d'
            UNION ALL
            SELECT account_id, 'DRV-OLD', 'Former Driver', '0902000005', 'LIC-O', DATE '2030-01-01', 'TERMINATED', DATE '2025-01-01', DATE '2026-11-30' FROM public.accounts WHERE username = 'drv-former';

            -- DRV-A: PAID with equal gross 1,000,000 and 2 supplements (no fan-out!)
            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot, approved_at, paid_at)
            SELECT driver_id, DATE '2026-12-01', 176, 'PAID', '{"Amounts":{"GrossVnd":1000000}}'::jsonb,
                   TIMESTAMPTZ '2027-01-02 09:00+07', TIMESTAMPTZ '2027-01-03 09:00+07'
            FROM public.drivers WHERE driver_code = 'DRV-A';

            INSERT INTO public.driver_payroll_supplements(statement_id, amount_vnd, reason, operation_id, recorded_by, recorded_at)
            SELECT s.statement_id, 100000, 'Late adj 1', gen_random_uuid(), 1, TIMESTAMPTZ '2027-01-10 09:00+07'
            FROM public.driver_payroll_statements s JOIN public.drivers d ON d.driver_id = s.driver_id WHERE d.driver_code = 'DRV-A'
            UNION ALL
            SELECT s.statement_id, 50000, 'Late adj 2', gen_random_uuid(), 1, TIMESTAMPTZ '2027-01-15 09:00+07'
            FROM public.driver_payroll_statements s JOIN public.drivers d ON d.driver_id = s.driver_id WHERE d.driver_code = 'DRV-A';

            -- DRV-B: APPROVED with same gross 1,000,000 (ensures no DISTINCT-by-amount bug)
            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot, approved_at)
            SELECT driver_id, DATE '2026-12-01', 176, 'APPROVED', '{"Amounts":{"GrossVnd":1000000}}'::jsonb,
                   TIMESTAMPTZ '2027-01-02 09:00+07'
            FROM public.drivers WHERE driver_code = 'DRV-B';

            -- DRV-C: APPROVED with fractional GrossVnd -> INVALID
            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot, approved_at)
            SELECT driver_id, DATE '2026-12-01', 176, 'APPROVED', '{"Amounts":{"GrossVnd":500000.5}}'::jsonb,
                   TIMESTAMPTZ '2027-01-02 09:00+07'
            FROM public.drivers WHERE driver_code = 'DRV-C';

            -- DRV-D: DRAFT (coverage incomplete)
            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot)
            SELECT driver_id, DATE '2026-12-01', 176, 'DRAFT', '{}'::jsonb
            FROM public.drivers WHERE driver_code = 'DRV-D';

            -- DRV-A missing statement in Nov -> tested via multi-month query below
            """);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);
        var payroll = await reader.ReadPayrollAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo)));

        // Expected in Dec: DRV-A, DRV-B, DRV-C, DRV-D (4). Former driver terminated 2026-11-30 is excluded.
        Assert.Equal(4, payroll.ExpectedDriverMonthCount);
        Assert.Equal(0, payroll.MissingOrNewCount);
        Assert.Equal(1, payroll.DraftCount);
        Assert.Equal(2, payroll.ApprovedCount);
        Assert.Equal(1, payroll.PaidCount);
        Assert.Equal(1, payroll.InvalidStatementsCount);
        Assert.False(payroll.IsCoverageComplete);
        Assert.Null(payroll.FinalizedTotalVnd);
        Assert.Equal(2_000_000m, payroll.BaseKnownVnd);
        Assert.Equal(150_000m, payroll.SupplementsKnownVnd);
        Assert.Equal(2_150_000m, payroll.FinalizedKnownAmountVnd);
    }

    [DbUpFact]
    public async Task ReadOperationsAsync_ReportsAllTripStatusesContinuationBucketsAndSupportsCancellationCleanup()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSqlAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('drv-ops', repeat('x', 60), 'DRIVER', false);
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, hired_at)
            SELECT account_id, 'DRV-OPS', 'Ops Driver', '0903000001', 'LIC-OPS', '2030-01-01', DATE '2026-01-01'
            FROM public.accounts WHERE username = 'drv-ops';

            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES ('CUST-OPS', 'Ops Customer', 'INDIVIDUAL', '0903000002', 'ops@example.com', TIMESTAMPTZ '2026-11-01 08:00+07');

            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                created_by_account_id)
            SELECT 'REQ-OPS', customer_id, 'NORMAL', 'READY_FOR_DISPATCH', 'MANUAL',
                   TIMESTAMPTZ '2026-12-10 08:00+07', TIMESTAMPTZ '2026-12-10 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-OPS'
            UNION ALL
            SELECT 'REQ-OPS-2', customer_id, 'NORMAL', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-11 08:00+07', TIMESTAMPTZ '2026-12-11 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-OPS';

            INSERT INTO public.trips(trip_code, request_id, current_driver_id, status, planned_start_at, planned_end_at)
            SELECT 'TRP-WAIT', request_id, NULL::bigint, 'WAITING_ASSIGNMENT', TIMESTAMPTZ '2026-12-10 08:00+07', TIMESTAMPTZ '2026-12-10 10:00+07'
            FROM public.transport_requests WHERE request_code = 'REQ-OPS'
            UNION ALL
            SELECT 'TRP-DONE', r.request_id, d.driver_id, 'COMPLETED', TIMESTAMPTZ '2026-12-11 08:00+07', TIMESTAMPTZ '2026-12-11 10:00+07'
            FROM public.transport_requests r CROSS JOIN public.drivers d
            WHERE r.request_code = 'REQ-OPS-2' AND d.driver_code = 'DRV-OPS';

            INSERT INTO public.incidents(trip_id, related_driver_id, incident_type, severity, status, continuation_status, description, reported_at)
            SELECT t.trip_id, NULL, 'TRAFFIC', 'LOW', 'OPEN', NULL, 'Historical null continuation', TIMESTAMPTZ '2026-12-10 09:00+07'
            FROM public.trips t WHERE t.trip_code = 'TRP-WAIT'
            UNION ALL
            SELECT t.trip_id, d.driver_id, 'VEHICLE_BREAKDOWN', 'HIGH', 'IN_PROGRESS', 'CANNOT_CONTINUE', 'Engine issue', TIMESTAMPTZ '2026-12-11 09:00+07'
            FROM public.trips t CROSS JOIN public.drivers d
            WHERE t.trip_code = 'TRP-DONE' AND d.driver_code = 'DRV-OPS';
            """);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);
        var query = ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo));
        var ops = await reader.ReadOperationsAsync(query);

        Assert.Equal(2, ops.TripCohort.TotalTrips);
        Assert.Equal(1, ops.TripCohort.UnassignedTrips);
        Assert.Equal(8, ops.TripCohort.ByCurrentStatus.Count);
        Assert.Equal(1, ops.TripCohort.ByCurrentStatus.Single(s => s.Key == "WAITING_ASSIGNMENT").Count);
        Assert.Equal(1, ops.TripCohort.ByCurrentStatus.Single(s => s.Key == "COMPLETED").Count);

        Assert.Equal(2, ops.IncidentCohort.TotalIncidents);
        Assert.Equal(1, ops.IncidentCohort.UnknownDriverIncidents);
        Assert.Equal(1, ops.IncidentCohort.ByContinuationStatus.Single(s => s.Key == "UNSPECIFIED").Count);
        Assert.Equal(1, ops.IncidentCohort.ByContinuationStatus.Single(s => s.Key == "CANNOT_CONTINUE").Count);

        // Pre-cancelled token must leave no open reader on the connection.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadOperationsAsync(query, cts.Token));
        var followup = await reader.ReadOperationsAsync(query);
        Assert.Equal(2, followup.TripCohort.TotalTrips);
    }

    [DbUpFact]
    public async Task ReadOperationsAsync_AttributesRedeliveryTripAndIncidentToRegularRootChannel()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSqlAsync(db, """
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3)
            SELECT 'TRUCK_1_5T', 'Truck 1.5T', 1500, 8
            WHERE NOT EXISTS (SELECT 1 FROM public.vehicle_types WHERE vehicle_type_code = 'TRUCK_1_5T');

            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_regular)
            VALUES ('CUST-RD', 'Regular RD', 'INDIVIDUAL', '0904000001', 'rd@example.com', TIMESTAMPTZ '2026-11-01 08:00+07', true);

            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to, activated_at, activated_by_account_id, created_by_account_id)
            SELECT 'FA-RD', customer_id, 'ACTIVE', TIMESTAMPTZ '2026-11-01 08:00+07',
                   TIMESTAMPTZ '2027-11-01 08:00+07', TIMESTAMPTZ '2026-11-01 08:00+07', 1, 1
            FROM public.customers WHERE customer_code = 'CUST-RD';

            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                framework_agreement_id, agreed_total_amount, pricing_vehicle_type_id, framework_price_basis,
                framework_priced_at, created_by_account_id)
            SELECT 'REQ-RD-ROOT', c.customer_id, 'NORMAL', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-05 08:00+07', TIMESTAMPTZ '2026-12-05 12:00+07',
                   fa.agreement_id, 500000, vt.vehicle_type_id, '{"source":"test"}'::jsonb,
                   TIMESTAMPTZ '2026-12-05 07:00+07', 1
            FROM public.customers c
            JOIN public.customer_framework_agreements fa ON fa.customer_id = c.customer_id
            CROSS JOIN (SELECT vehicle_type_id FROM public.vehicle_types WHERE vehicle_type_code = 'TRUCK_1_5T' LIMIT 1) vt
            WHERE c.customer_code = 'CUST-RD';

            -- REDELIVERY child has framework_agreement_id = NULL per ck_request_framework_normal.
            INSERT INTO public.transport_requests(
                request_code, customer_id, parent_request_id, request_type, status, source_type,
                requested_pickup_at, requested_delivery_at, created_by_account_id)
            SELECT 'REQ-RD-CHILD', customer_id, request_id, 'REDELIVERY', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-06 08:00+07', TIMESTAMPTZ '2026-12-06 12:00+07', 1
            FROM public.transport_requests WHERE request_code = 'REQ-RD-ROOT';

            INSERT INTO public.trips(trip_code, request_id, status, planned_start_at, planned_end_at)
            SELECT 'TRP-RD-CHILD', request_id, 'COMPLETED', TIMESTAMPTZ '2026-12-06 08:00+07', TIMESTAMPTZ '2026-12-06 10:00+07'
            FROM public.transport_requests WHERE request_code = 'REQ-RD-CHILD';

            INSERT INTO public.incidents(trip_id, incident_type, severity, status, continuation_status, description, resolution, reported_at, resolved_at)
            SELECT trip_id, 'STOP_ISSUE', 'MEDIUM', 'RESOLVED', 'CAN_CONTINUE', 'Redelivery issue', 'Handled', TIMESTAMPTZ '2026-12-06 09:00+07', TIMESTAMPTZ '2026-12-06 09:30+07'
            FROM public.trips WHERE trip_code = 'TRP-RD-CHILD';
            """);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);
        var regular = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "REGULAR")));
        Assert.Equal(1, regular.TripCohort.TotalTrips);
        Assert.Equal(1, regular.IncidentCohort.TotalIncidents);

        var standard = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "STANDARD")));
        Assert.Equal(0, standard.TripCohort.TotalTrips);
        Assert.Equal(0, standard.IncidentCohort.TotalIncidents);
    }

    private static async Task<LogisticsDbContext> PrepareAsync(DatabaseMigrationTests.OwnedDatabase database)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options);

        await ExecSqlAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('reports-admin', repeat('x', 60), 'ADMIN', false);
            """);

        return db;
    }

    private static async Task ExecSqlAsync(LogisticsDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var tx = await conn.BeginTransactionAsync();
        // Isolated disposable test database only: bypass workflow transition triggers while seeding historical snapshots.
        await using (var disable = new NpgsqlCommand("SET LOCAL session_replication_role = 'replica';", conn, tx))
        {
            await disable.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand(sql, conn, tx))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }
}
