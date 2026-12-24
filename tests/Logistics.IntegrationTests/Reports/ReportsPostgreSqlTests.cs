using System.Text.Json;
using Logistics.Application.Reports;
using Logistics.Application.Settings;
using Logistics.Contracts.Reports;
using Logistics.Contracts.Settings;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Reports;
using Logistics.Infrastructure.TransportRequests;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Reports;

public sealed class ReportsPostgreSqlTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubSettingsReader : ISystemSettingsReader
    {
        public Task<SystemSettingsData> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSettingsData
            {
                CompanyName = "CÔNG TY KIỂM THỬ",
                CompanyAddress = "123 Lê Lợi, TP.HCM"
            });
    }

    [DbUpFact]
    public async Task ReadSummaryAsync_EnforcesSnapshotIsolationDuringConcurrentWritesAndRejectsAmbientTransaction()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSeedAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('drv-snap', repeat('x', 60), 'DRIVER', false);

            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status, hired_at)
            SELECT account_id, 'DRV-SNAP', 'Snap Driver', '0905000001', 'LIC-S1', DATE '2030-01-01', 'ACTIVE', DATE '2026-01-01'
            FROM public.accounts WHERE username = 'drv-snap';

            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot, approved_at, paid_at)
            SELECT driver_id, DATE '2026-12-01', 176, 'PAID', '{"Amounts":{"GrossVnd":2000000}}'::jsonb,
                   TIMESTAMPTZ '2027-01-02 09:00+07', TIMESTAMPTZ '2027-01-03 09:00+07'
            FROM public.drivers WHERE driver_code = 'DRV-SNAP';
            """);

        var clock = new FixedTimeProvider(new DateTimeOffset(2027, 1, 5, 10, 0, 0, TimeSpan.Zero));
        var service = new ReportReadService(db, new AdoNetReportReader(db), new StubSettingsReader(), clock);

        // Ambient EF transaction must be rejected.
        await using (var existingTx = await db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ReadSummaryAsync(new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31))));
            await existingTx.RollbackAsync();
        }

        // First read sees 2,000,000 VND payroll.
        var before = await service.ReadSummaryAsync(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        Assert.Equal(2_000_000m, before.Payroll.FinalizedTotalVnd);
        Assert.True(before.Payroll.IsCoverageComplete);
        Assert.Equal("CÔNG TY KIỂM THỬ", before.CompanyHeader.CompanyName);

        // Concurrent connection verifies RepeatableRead snapshot sees pre-commit state.
        await using var connA = new NpgsqlConnection(database.ConnectionString);
        await using var connB = new NpgsqlConnection(database.ConnectionString);
        await connA.OpenAsync();
        await connB.OpenAsync();

        await using var txA = await connA.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await using (var ro = new NpgsqlCommand("SET TRANSACTION READ ONLY", connA, txA))
        {
            await ro.ExecuteNonQueryAsync();
        }

        long initialCount;
        await using (var q1 = new NpgsqlCommand("SELECT COUNT(*)::bigint FROM public.driver_payroll_supplements", connA, txA))
        {
            initialCount = (long)(await q1.ExecuteScalarAsync())!;
        }

        await using (var insertSupp = new NpgsqlCommand("""
            INSERT INTO public.driver_payroll_supplements(statement_id, amount_vnd, reason, operation_id, recorded_by)
            SELECT statement_id, 300000, 'Concurrent supplement', gen_random_uuid(), 1
            FROM public.driver_payroll_statements LIMIT 1;
            """, connB))
        {
            await insertSupp.ExecuteNonQueryAsync();
        }

        long snapshotCount;
        await using (var q2 = new NpgsqlCommand("SELECT COUNT(*)::bigint FROM public.driver_payroll_supplements", connA, txA))
        {
            snapshotCount = (long)(await q2.ExecuteScalarAsync())!;
        }

        Assert.Equal(0, initialCount);
        Assert.Equal(0, snapshotCount);
        await txA.DisposeAsync();

        // Subsequent fresh report snapshot sees the committed supplement.
        var after = await service.ReadSummaryAsync(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        Assert.Equal(2_300_000m, after.Payroll.FinalizedTotalVnd);
        Assert.Equal(300_000m, after.Payroll.SupplementsKnownVnd);
    }

    [DbUpFact]
    public async Task ReadSummaryAsync_GatesRevenueLessPayrollAndHandlesSubMonthAndChannelAndTopCustomersOptionA()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        await ExecSeedAsync(db, """
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3)
            SELECT 'TRUCK_1_5T', 'Truck 1.5T', 1500, 8
            WHERE NOT EXISTS (SELECT 1 FROM public.vehicle_types WHERE vehicle_type_code = 'TRUCK_1_5T');

            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('drv-rev', repeat('x', 60), 'DRIVER', false);
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status, hired_at)
            SELECT account_id, 'DRV-REV', 'Rev Driver', '0905100001', 'LIC-R1', DATE '2030-01-01', 'ACTIVE', DATE '2026-01-01'
            FROM public.accounts WHERE username = 'drv-rev';

            INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot, approved_at)
            SELECT driver_id, DATE '2026-12-01', 176, 'APPROVED', '{"Amounts":{"GrossVnd":1000000}}'::jsonb,
                   TIMESTAMPTZ '2027-01-02 09:00+07'
            FROM public.drivers WHERE driver_code = 'DRV-REV';

            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES ('CUST-REV', 'Rev Customer', 'INDIVIDUAL', '0905100002', 'rev@example.com', TIMESTAMPTZ '2026-11-01 08:00+07');

            -- Completed standard request with NO current_contract -> period exclusion if operational date exists, else unattributed issue.
            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                created_by_account_id)
            SELECT 'REQ-UNATTR', customer_id, 'NORMAL', 'COMPLETED', 'MANUAL',
                   TIMESTAMPTZ '2026-12-05 08:00+07', TIMESTAMPTZ '2026-12-05 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-REV';

            -- Cross-period cash receipt in Dec for an order not completed in Dec
            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                created_by_account_id)
            SELECT 'REQ-OTHER-PERIOD', customer_id, 'NORMAL', 'READY_FOR_DISPATCH', 'MANUAL',
                   TIMESTAMPTZ '2027-01-10 08:00+07', TIMESTAMPTZ '2027-01-10 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-REV';

            INSERT INTO public.quotations(
                quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount,
                valid_until, created_by_account_id)
            SELECT 'QT-DEC', request_id, 1, 'ACCEPTED', 2500000, 0, 2500000,
                   CURRENT_TIMESTAMP + INTERVAL '7 days', 1
            FROM public.transport_requests WHERE request_code = 'REQ-OTHER-PERIOD';

            INSERT INTO public.contracts(
                contract_number, request_id, quotation_id, version_number, status, customer_snapshot,
                total_amount, deposit_percentage, deposit_amount, remaining_amount, accepted_at, created_by_account_id)
            SELECT 'HD-DEC', r.request_id, q.quotation_id, 1, 'ACTIVE', '{}'::jsonb,
                   2500000, 30, 750000, 1750000, TIMESTAMPTZ '2026-12-01 09:00+07', 1
            FROM public.transport_requests r JOIN public.quotations q ON q.request_id = r.request_id
            WHERE r.request_code = 'REQ-OTHER-PERIOD';

            INSERT INTO public.payment_transactions(
                contract_id, request_id, purpose, provider, status, amount_comparison_status,
                expected_amount, paid_amount, provider_reference, paid_at)
            SELECT contract_id, NULL, 'DEPOSIT', 'VNPAY_SANDBOX', 'SUCCESS', 'EXACT',
                   750000, 750000, 'VNP-CROSS-PERIOD', TIMESTAMPTZ '2026-12-20 11:00+07'
            FROM public.contracts WHERE contract_number = 'HD-DEC';
            """);

        var clock = new FixedTimeProvider(new DateTimeOffset(2027, 1, 5, 10, 0, 0, TimeSpan.Zero));
        var service = new ReportReadService(db, new AdoNetReportReader(db), new StubSettingsReader(), clock);

        var fullMonth = await service.ReadSummaryAsync(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        Assert.Equal(750_000m, fullMonth.CashCollected.TotalVnd);
        Assert.False(fullMonth.RecognizedRevenue.IsComplete);
        Assert.NotEmpty(fullMonth.RecognizedRevenue.UnattributedFinanceIssues);
        Assert.Null(fullMonth.RevenueLessDriverPayrollVnd);
        Assert.Contains("Doanh thu ghi nhận", fullMonth.RevenueLessDriverPayrollUnavailableReason);

        var subMonth = await service.ReadSummaryAsync(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15)));
        Assert.Null(subMonth.RevenueLessDriverPayrollVnd);
        Assert.Contains("trọn tháng", subMonth.RevenueLessDriverPayrollUnavailableReason);

        var standardOnly = await service.ReadSummaryAsync(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "DAY", "STANDARD"));
        Assert.Null(standardOnly.RevenueLessDriverPayrollVnd);
        Assert.Contains("kênh đơn", standardOnly.RevenueLessDriverPayrollUnavailableReason);
    }

    [DbUpFact]
    public async Task ReadManyAsync_HandlesPostgreSqlFailedAtProjectionEquivalently()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var now = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        await ExecSeedAsync(db, """
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES ('CUST-FAIL', 'Fail Customer', 'INDIVIDUAL', '0905200001', 'fail@example.com', TIMESTAMPTZ '2026-11-01 08:00+07');

            INSERT INTO public.transport_requests(
                request_code, customer_id, request_type, status, source_type, requested_pickup_at, requested_delivery_at,
                created_by_account_id)
            SELECT 'REQ-FAIL', customer_id, 'NORMAL', 'IN_PROGRESS', 'MANUAL',
                   TIMESTAMPTZ '2026-12-10 08:00+07', TIMESTAMPTZ '2026-12-10 12:00+07', 1
            FROM public.customers WHERE customer_code = 'CUST-FAIL';

            INSERT INTO public.trips(trip_code, request_id, status, planned_start_at, planned_end_at, actual_start_at)
            SELECT 'TRP-FAIL', request_id, 'IN_PROGRESS', TIMESTAMPTZ '2026-12-10 08:00+07',
                   TIMESTAMPTZ '2026-12-10 10:00+07', TIMESTAMPTZ '2026-12-10 08:15+07'
            FROM public.transport_requests WHERE request_code = 'REQ-FAIL';

            INSERT INTO public.incidents(trip_id, incident_type, severity, status, continuation_status, description, reported_at)
            SELECT trip_id, 'VEHICLE_BREAKDOWN', 'HIGH', 'OPEN', 'CANNOT_CONTINUE', 'Engine failed', TIMESTAMPTZ '2026-12-10 09:20+07'
            FROM public.trips WHERE trip_code = 'TRP-FAIL';

            UPDATE public.trips
            SET status = 'FAILED',
                failed_at = TIMESTAMPTZ '2026-12-10 09:30+07',
                failed_by_account_id = 1,
                failure_incident_id = (SELECT incident_id FROM public.incidents LIMIT 1)
            WHERE trip_code = 'TRP-FAIL';
            """);

        var tripId = await db.Trips.Select(t => t.Id).SingleAsync();
        var progress = new Logistics.Contracts.TransportRequests.RequestFulfillment
        {
            RequestId = 1,
            RootRequestId = 1,
            RequestStatus = "COMPLETED",
            RootStatus = "COMPLETED",
            RootStarted = true,
            RootObligationsComplete = true,
            RootTripsCompleted = true,
            Executions = [new(1, "REQ-FAIL", "COMPLETED", false, tripId, "TRP-FAIL", "FAILED", "FAILED", true, true)]
        };

        var single = await FulfillmentCompletionEvidence.ReadAsync(db, progress, now, CancellationToken.None);
        var batched = await FulfillmentCompletionEvidence.ReadManyAsync(db, [progress], now, CancellationToken.None);

        Assert.Equal(single, batched[1]);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 2, 30, 0, TimeSpan.Zero), single.OperationsFinishedAt);
    }

    private static async Task<LogisticsDbContext> PrepareAsync(DatabaseMigrationTests.OwnedDatabase database)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options);

        await ExecSeedAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('reports-svc-admin', repeat('x', 60), 'ADMIN', false);
            """);

        return db;
    }

    private static async Task ExecSeedAsync(LogisticsDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var tx = await conn.BeginTransactionAsync();
        // Isolated disposable test DB only: seed historical fixtures without fighting multi-step workflow triggers.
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
