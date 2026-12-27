using System.Data.Common;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Payroll;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Drivers;

public sealed class DriverOverhaulPostgreSqlTests
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly DateOnly October = new(2026, 10, 1);
    private static readonly DateOnly November = new(2026, 11, 1);

    internal sealed record HistoryFixtureDates(
        DateOnly DbTodayVn,
        DateOnly ActiveDayVn,
        DateOnly FailedDayVn,
        DateTimeOffset SyntheticNowUtc,
        DateTimeOffset Day90Start,
        DateTimeOffset Day5,
        DateOnly[] ScheduleWeekStarts);

    internal static HistoryFixtureDates ResolveHistoryFixtureDates(DateTimeOffset dbNowUtc)
    {
        var dbTodayVn = DateOnly.FromDateTime(dbNowUtc.ToOffset(VietnamOffset).DateTime);
        var activeDayVn = dbTodayVn.AddDays(1);
        if (activeDayVn.DayOfWeek == DayOfWeek.Sunday)
        {
            activeDayVn = activeDayVn.AddDays(1);
        }

        var failedDayVn = dbTodayVn.AddDays(-1);
        if (failedDayVn.DayOfWeek == DayOfWeek.Sunday)
        {
            failedDayVn = failedDayVn.AddDays(-1);
        }

        var syntheticNowUtc = new DateTimeOffset(activeDayVn.ToDateTime(new TimeOnly(17, 0)), VietnamOffset).ToUniversalTime();
        var day90Start = new DateTimeOffset(activeDayVn.AddDays(-89).ToDateTime(TimeOnly.MinValue), VietnamOffset);
        var day5 = new DateTimeOffset(dbTodayVn.AddDays(-5).ToDateTime(new TimeOnly(8, 0)), VietnamOffset);

        static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var scheduleWeekStarts = new[] { WeekStart(failedDayVn), WeekStart(activeDayVn) }
            .Distinct()
            .OrderBy(d => d)
            .ToArray();

        return new HistoryFixtureDates(
            dbTodayVn,
            activeDayVn,
            failedDayVn,
            syntheticNowUtc,
            day90Start,
            day5,
            scheduleWeekStarts);
    }

    [Fact]
    public void HistoryFixtureAnchorAvoidsSundaysAndKeepsActiveTripInFutureAcrossBoundaries()
    {
        var samples = new[]
        {
            new DateTimeOffset(2026, 12, 26, 12, 0, 0, VietnamOffset), // Saturday
            new DateTimeOffset(2026, 12, 27, 12, 0, 0, VietnamOffset), // Sunday
            new DateTimeOffset(2026, 12, 28, 12, 0, 0, VietnamOffset), // Monday
            new DateTimeOffset(2026, 12, 25, 23, 55, 0, VietnamOffset), // Friday 23:55 VN
            new DateTimeOffset(2026, 12, 26, 0, 5, 0, VietnamOffset), // Saturday 00:05 VN
            new DateTimeOffset(2026, 12, 27, 23, 55, 0, VietnamOffset), // Sunday 23:55 VN
            new DateTimeOffset(2026, 12, 28, 0, 5, 0, VietnamOffset) // Monday 00:05 VN
        };

        foreach (var sample in samples)
        {
            var dbNowUtc = sample.ToUniversalTime();
            var anchor = ResolveHistoryFixtureDates(dbNowUtc);

            Assert.NotEqual(DayOfWeek.Sunday, anchor.ActiveDayVn.DayOfWeek);
            Assert.NotEqual(DayOfWeek.Sunday, anchor.FailedDayVn.DayOfWeek);

            var activeOccupiedUntil = new DateTimeOffset(anchor.ActiveDayVn.ToDateTime(new TimeOnly(21, 0)), VietnamOffset).ToUniversalTime();
            Assert.True(activeOccupiedUntil > dbNowUtc);

            var failedAt = new DateTimeOffset(anchor.FailedDayVn.ToDateTime(new TimeOnly(15, 35)), VietnamOffset).ToUniversalTime();
            Assert.True(failedAt < dbNowUtc);
            Assert.True(anchor.Day5.AddHours(3).ToUniversalTime() < dbNowUtc);
            Assert.True(anchor.Day5 >= anchor.Day90Start);
            Assert.True(anchor.FailedDayVn >= DateOnly.FromDateTime(anchor.Day90Start.ToOffset(VietnamOffset).DateTime));

            foreach (var shiftDay in new[] { anchor.FailedDayVn, anchor.ActiveDayVn })
            {
                Assert.Contains(anchor.ScheduleWeekStarts, weekStart =>
                    shiftDay >= weekStart && shiftDay <= weekStart.AddDays(5));
            }
        }
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow.ToUniversalTime();
    }

    private sealed class QueryCountingInterceptor : DbCommandInterceptor
    {
        public int QueryCount { get; private set; }
        public void Reset() => QueryCount = 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                QueryCount++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                QueryCount++;
            }

            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class PauseAfterSqlInterceptor(Func<string, bool> matches) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fired;

        public Task Reached => _reached.Task;
        public void Release() => _release.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private static LogisticsDbContext CreateContext(string connectionString, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connectionString);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return new LogisticsDbContext(builder.Options);
    }

    private static TripExecutionService CreateExecutionService(LogisticsDbContext db, TimeProvider clock) =>
        new(
            db,
            clock,
            Options.Create(new CompanyHandoverOptions
            {
                Latitude = 10.85m,
                Longitude = 106.76m,
                VerificationSource = "test-fixture"
            }),
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));

    private static async Task<(long AdminAccountId, long Driver1Id, long Driver1AccountId, long Driver2Id, long Driver2AccountId)>
        BootstrapAndSeedPayrollAsync(DatabaseMigrationTests.OwnedDatabase database)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES
                ('ovh-admin', repeat('x', 60), 'ADMIN', 'ACTIVE', false),
                ('ovh-driver1', repeat('x', 60), 'DRIVER', 'ACTIVE', false),
                ('ovh-driver2', repeat('x', 60), 'DRIVER', 'ACTIVE', false);

            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, hired_at)
            SELECT account_id, 'DRV-OVH1', 'Tai xe Mot', '0901000001', '012345678901', '2030-01-01', DATE '2026-10-15'
            FROM public.accounts WHERE username = 'ovh-driver1';

            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, hired_at)
            SELECT account_id, 'DRV-OVH2', 'Tai xe Hai', '0901000002', '012345678902', '2030-01-01', DATE '2026-10-15'
            FROM public.accounts WHERE username = 'ovh-driver2';

            INSERT INTO public.work_schedules(schedule_code, period_start, period_end, status, published_at)
            SELECT 'OVH-' || week::date, week::date, week::date + 6, 'PUBLISHED', week::date - 1
            FROM generate_series(DATE '2026-10-12', DATE '2026-12-28', INTERVAL '7 days') AS week;

            INSERT INTO public.work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            SELECT ws.work_schedule_id, d.driver_id, 'SHIFT', fixture.shift, fixture.start_at, fixture.start_at + INTERVAL '8 hours'
            FROM public.work_schedules ws
            CROSS JOIN public.drivers d
            JOIN (VALUES
                (DATE '2026-10-19', 'MORNING', TIMESTAMPTZ '2026-10-19 06:00+07'),
                (DATE '2026-10-26', 'NIGHT',   TIMESTAMPTZ '2026-10-30 22:00+07'),
                (DATE '2026-11-30', 'NIGHT',   TIMESTAMPTZ '2026-11-30 22:00+07')
            ) AS fixture(week_start, shift, start_at) ON fixture.week_start = ws.period_start
            WHERE d.driver_code = 'DRV-OVH1';
            """, conn);
        await cmd.ExecuteNonQueryAsync();

        async Task<long> QueryId(string sql)
        {
            await using var c = new NpgsqlCommand(sql, conn);
            return Convert.ToInt64(await c.ExecuteScalarAsync());
        }

        return (
            await QueryId("SELECT account_id FROM public.accounts WHERE username = 'ovh-admin'"),
            await QueryId("SELECT driver_id FROM public.drivers WHERE driver_code = 'DRV-OVH1'"),
            await QueryId("SELECT account_id FROM public.accounts WHERE username = 'ovh-driver1'"),
            await QueryId("SELECT driver_id FROM public.drivers WHERE driver_code = 'DRV-OVH2'"),
            await QueryId("SELECT account_id FROM public.accounts WHERE username = 'ovh-driver2'"));
    }

    [DbUpFact]
    public async Task MyPayrollHidesDraftFreezesApprovedReopensPaidSupplementSeparatedAndIsolatesDrivers()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var ids = await BootstrapAndSeedPayrollAsync(owned);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));

        await using var db = CreateContext(owned.ConnectionString);
        var payroll = new DriverPayrollService(db, clock);

        await payroll.SetSalaryAsync(ids.Driver1Id, October, new(October, 8_800_000m), ids.AdminAccountId, default);
        await payroll.SaveDraftAsync(ids.Driver1Id, November, new(176m, null), ids.AdminAccountId, default);

        // DRAFT is strictly hidden from Driver.
        var novDraft = await payroll.GetMyPayrollAsync(ids.Driver1AccountId, November, default);
        Assert.False(novDraft.IsFinalized);
        Assert.Equal("NOT_FINALIZED", novDraft.Status);
        Assert.Null(novDraft.Amounts);
        Assert.Empty(novDraft.AvailableMonths);

        // Confirm and approve October.
        await payroll.SaveDraftAsync(ids.Driver1Id, October, new(176m, null), ids.AdminAccountId, default);
        await payroll.ConfirmWeekAsync(ids.Driver1Id, October, new(2026, 10, 19), ids.AdminAccountId, default);
        var reviewed = await payroll.ConfirmWeekAsync(ids.Driver1Id, October, new(2026, 10, 26), ids.AdminAccountId, default);
        var approved = await payroll.ChangeStateAsync(
            ids.Driver1Id, October, new(reviewed.Header.StatementVersion!.Value, null, reviewed.CalculationBasis), "APPROVED", ids.AdminAccountId, default);
        Assert.Equal(920_000m, approved.Amounts!.GrossVnd);

        // Mutate live driver hiring date AFTER approval — driver read must keep frozen snapshot intact.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.drivers SET hired_at = DATE '2026-10-25' WHERE driver_id = {ids.Driver1Id}");

        var myApproved = await payroll.GetMyPayrollAsync(ids.Driver1AccountId, null, default);
        Assert.True(myApproved.IsFinalized);
        Assert.Equal(October, myApproved.Month);
        Assert.Equal("APPROVED", myApproved.Status);
        Assert.Equal(920_000m, myApproved.Amounts!.GrossVnd);
        Assert.Equal(2, myApproved.ConfirmedCount);
        Assert.Equal(2, myApproved.AttendanceCount);
        Assert.Equal([October], myApproved.AvailableMonths);

        // Cross-driver isolation: Driver 2 sees nothing from Driver 1.
        var peerView = await payroll.GetMyPayrollAsync(ids.Driver2AccountId, October, default);
        Assert.False(peerView.IsFinalized);
        Assert.Equal("NOT_FINALIZED", peerView.Status);
        Assert.Empty(peerView.AvailableMonths);

        // Reopen APPROVED -> DRAFT hides the statement again.
        var reopened = await payroll.ChangeStateAsync(
            ids.Driver1Id, October, new(approved.Header.StatementVersion!.Value, "Kiem tra lai", null), "DRAFT", ids.AdminAccountId, default);
        Assert.Equal("DRAFT", reopened.Header.Status);
        var whileReopened = await payroll.GetMyPayrollAsync(ids.Driver1AccountId, October, default);
        Assert.False(whileReopened.IsFinalized);
        Assert.Empty(whileReopened.AvailableMonths);

        // Restore original hired_at so re-approval gives 920_000, mark PAID, and record a separate supplement.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.drivers SET hired_at = DATE '2026-10-15' WHERE driver_id = {ids.Driver1Id}");
        var refreshed = await payroll.DetailAsync(ids.Driver1Id, October, default);
        var reApproved = await payroll.ChangeStateAsync(
            ids.Driver1Id, October, new(refreshed.Header.StatementVersion!.Value, null, refreshed.CalculationBasis), "APPROVED", ids.AdminAccountId, default);
        await payroll.ChangeStateAsync(
            ids.Driver1Id, October, new(reApproved.Header.StatementVersion!.Value, null, null), "PAID", ids.AdminAccountId, default);
        await payroll.SupplementAsync(
            ids.Driver1Id, October, new(75_000m, "Phu cap them", Guid.NewGuid()), ids.AdminAccountId, default);

        var myPaid = await payroll.GetMyPayrollAsync(ids.Driver1AccountId, October, default);
        Assert.True(myPaid.IsFinalized);
        Assert.Equal("PAID", myPaid.Status);
        Assert.Equal(920_000m, myPaid.Amounts!.GrossVnd);
        Assert.Equal(75_000m, myPaid.SupplementTotalVnd);
        Assert.Equal(995_000m, myPaid.CombinedTotalVnd);
        Assert.Single(myPaid.Supplements);
    }

    [DbUpFact]
    public async Task MyPayrollSnapshotIsolatesConcurrentSupplementInsert()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var ids = await BootstrapAndSeedPayrollAsync(owned);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));

        await using (var setupDb = CreateContext(owned.ConnectionString))
        {
            var setupPayroll = new DriverPayrollService(setupDb, clock);
            await setupPayroll.SetSalaryAsync(ids.Driver1Id, October, new(October, 8_800_000m), ids.AdminAccountId, default);
            await setupPayroll.SaveDraftAsync(ids.Driver1Id, October, new(176m, null), ids.AdminAccountId, default);
            await setupPayroll.ConfirmWeekAsync(ids.Driver1Id, October, new(2026, 10, 19), ids.AdminAccountId, default);
            var reviewed = await setupPayroll.ConfirmWeekAsync(ids.Driver1Id, October, new(2026, 10, 26), ids.AdminAccountId, default);
            var approved = await setupPayroll.ChangeStateAsync(
                ids.Driver1Id, October, new(reviewed.Header.StatementVersion!.Value, null, reviewed.CalculationBasis), "APPROVED", ids.AdminAccountId, default);
            await setupPayroll.ChangeStateAsync(
                ids.Driver1Id, October, new(approved.Header.StatementVersion!.Value, null, null), "PAID", ids.AdminAccountId, default);
        }

        var interceptor = new PauseAfterSqlInterceptor(sql =>
            sql.Contains("driver_payroll_statements", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("status IN ('APPROVED','PAID')", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("snapshot::text", StringComparison.OrdinalIgnoreCase));

        await using var readerDb = CreateContext(owned.ConnectionString, interceptor);
        await using var writerDb = CreateContext(owned.ConnectionString);
        var readerService = new DriverPayrollService(readerDb, clock);
        var writerService = new DriverPayrollService(writerDb, clock);

        var readTask = readerService.GetMyPayrollAsync(ids.Driver1AccountId, October, default);
        await interceptor.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        await writerService.SupplementAsync(
            ids.Driver1Id, October, new(50_000m, "Bo sung dong thoi", Guid.NewGuid()), ids.AdminAccountId, default);
        interceptor.Release();

        var snapshotResult = await readTask;
        Assert.Equal("PAID", snapshotResult.Status);
        Assert.Empty(snapshotResult.Supplements);
        Assert.Equal(0m, snapshotResult.SupplementTotalVnd);

        var freshResult = await writerService.GetMyPayrollAsync(ids.Driver1AccountId, October, default);
        Assert.Single(freshResult.Supplements);
        Assert.Equal(50_000m, freshResult.SupplementTotalVnd);
    }

    [DbUpFact]
    public async Task HistoryFiltersOwnershipParityEvidenceAndBoundedQueryCount()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var dbNowUtc = DateTimeOffset.UtcNow;
        var anchor = ResolveHistoryFixtureDates(dbNowUtc);
        var todayVn = anchor.ActiveDayVn;
        var clock = new FixedClock(anchor.SyntheticNowUtc);

        await using var conn = new NpgsqlConnection(owned.ConnectionString);
        await conn.OpenAsync();

        async Task<long> Insert(string sql, params (string Name, object Value)[] args)
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (name, value) in args)
            {
                cmd.Parameters.AddWithValue(name, value is DateTimeOffset dto ? dto.ToUniversalTime() : value);
            }

            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        var adminId = await Insert("""
            INSERT INTO accounts(username, password_hash, role, status, must_change_password)
            VALUES ('h-admin', repeat('x', 60), 'ADMIN', 'ACTIVE', false) RETURNING account_id
            """);
        var driverAAccountId = await Insert("""
            INSERT INTO accounts(username, password_hash, role, status, must_change_password)
            VALUES ('h-driver-a', repeat('x', 60), 'DRIVER', 'ACTIVE', false) RETURNING account_id
            """);
        var driverBAccountId = await Insert("""
            INSERT INTO accounts(username, password_hash, role, status, must_change_password)
            VALUES ('h-driver-b', repeat('x', 60), 'DRIVER', 'ACTIVE', false) RETURNING account_id
            """);
        var driverAId = await Insert("""
            INSERT INTO drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at)
            VALUES (@acc, 'DRV-HA', 'Driver A', '0902000001', '012345678911', DATE '2030-01-01') RETURNING driver_id
            """, ("acc", driverAAccountId));
        var driverBId = await Insert("""
            INSERT INTO drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at)
            VALUES (@acc, 'DRV-HB', 'Driver B', '0902000002', '012345678912', DATE '2030-01-01') RETURNING driver_id
            """, ("acc", driverBAccountId));

        // Published weekly schedule(s) covering TRIP-H3 (failedDayVn AFTERNOON), TRIP-H4 & TRIP-H5 (activeDayVn AFTERNOON).
        var schedulesByWeek = new Dictionary<DateOnly, long>();
        for (var i = 0; i < anchor.ScheduleWeekStarts.Length; i++)
        {
            var weekStart = anchor.ScheduleWeekStarts[i];
            schedulesByWeek[weekStart] = await Insert("""
                INSERT INTO work_schedules(schedule_code, period_start, period_end, status, published_at)
                VALUES (@code, @ps, @pe, 'PUBLISHED', CURRENT_TIMESTAMP) RETURNING work_schedule_id
                """, ("code", $"SCH-OVH-H-{i}"), ("ps", weekStart), ("pe", weekStart.AddDays(6)));
        }

        static DateOnly WeekStartFor(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        foreach (var (drvId, day, shift, startHour) in new[]
        {
            (driverAId, anchor.FailedDayVn, "AFTERNOON", 14),
            (driverAId, anchor.ActiveDayVn, "AFTERNOON", 14),
            (driverBId, anchor.ActiveDayVn, "AFTERNOON", 14)
        })
        {
            var schedId = schedulesByWeek[WeekStartFor(day)];
            var shStart = new DateTimeOffset(day.ToDateTime(new TimeOnly(startHour, 0)), VietnamOffset);
            await Insert("""
                INSERT INTO work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
                VALUES (@sch, @drv, 'SHIFT', @shift, @s, @e) RETURNING work_schedule_entry_id
                """, ("sch", schedId), ("drv", drvId), ("shift", shift), ("s", shStart), ("e", shStart.AddHours(8)));
        }
        var customerId = await Insert("""
            INSERT INTO customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES ('CUST-H1', 'Khach Lich Su', 'INDIVIDUAL', '0903000001', 'h@example.invalid', CURRENT_TIMESTAMP)
            RETURNING customer_id
            """);

        var pricingId = await Insert("""
            INSERT INTO pricing_rules(rule_code, price_per_kg, effective_from)
            VALUES ('PR-OVH-1', 100, CURRENT_TIMESTAMP) RETURNING pricing_rule_id
            """);

        async Task<(long TripId, long PickupStopId, long Delivery1Id, long Delivery2Id)> SeedTrip(
            string code,
            string status,
            DateTimeOffset plannedStart,
            DateTimeOffset? actualStart,
            DateTimeOffset? completedAt,
            long? currentDriverId,
            string assignmentKind,
            decimal delivered1Qty = 10m,
            decimal delivered1Wt = 100m,
            decimal delivered2Qty = 10m,
            decimal delivered2Wt = 100m,
            int handoverAttachments = 0,
            string delivery1Status = "COMPLETED",
            string delivery2Status = "COMPLETED")
        {
            var reqId = await Insert("""
                INSERT INTO transport_requests(request_code, customer_id, source_type, status, approved_at, total_weight_kg,
                    requested_pickup_at, requested_delivery_at)
                VALUES (@code, @cust, 'MANUAL', 'READY_FOR_DISPATCH', CURRENT_TIMESTAMP, 200,
                    CURRENT_TIMESTAMP - INTERVAL '1 day', CURRENT_TIMESTAMP + INTERVAL '2 days')
                RETURNING request_id
                """, ("code", code + "-R"), ("cust", customerId));

            var rPick = await Insert("""
                INSERT INTO request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
                VALUES (@req, 'PICKUP', 1, 'P', '0901234567', @addr, 10.8, 106.7, CURRENT_TIMESTAMP) RETURNING request_stop_id
                """, ("req", reqId), ("addr", code + " Pickup 1"));
            var rDel1 = await Insert("""
                INSERT INTO request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
                VALUES (@req, 'DELIVERY', 2, 'D1', '0901234567', @addr, 10.81, 106.71, CURRENT_TIMESTAMP) RETURNING request_stop_id
                """, ("req", reqId), ("addr", code + " Del 1"));
            var rDel2 = await Insert("""
                INSERT INTO request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
                VALUES (@req, 'DELIVERY', 3, 'D2', '0901234567', @addr, 10.82, 106.72, CURRENT_TIMESTAMP) RETURNING request_stop_id
                """, ("req", reqId), ("addr", code + " Del 2"));

            var lot1Id = await Insert("""
                INSERT INTO cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3)
                VALUES (@req, @p, @d, @code, 'Hang test 1', 10, 'BOX', 100, 1) RETURNING cargo_lot_id
                """, ("req", reqId), ("p", rPick), ("d", rDel1), ("code", code + "-L1"));
            var lot2Id = await Insert("""
                INSERT INTO cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3)
                VALUES (@req, @p, @d, @code, 'Hang test 2', 10, 'BOX', 100, 1) RETURNING cargo_lot_id
                """, ("req", reqId), ("p", rPick), ("d", rDel2), ("code", code + "-L2"));

            var quotationId = await Insert("""
                INSERT INTO quotations(quotation_number, request_id, pricing_rule_id, version_number, status, subtotal_amount, total_amount, valid_until)
                VALUES (@code, @req, @pr, 1, 'ACCEPTED', 100, 100, CURRENT_TIMESTAMP + INTERVAL '2 days') RETURNING quotation_id
                """, ("code", code + "-Q"), ("req", reqId), ("pr", pricingId));
            var contractId = await Insert("""
                INSERT INTO contracts(contract_number, request_id, quotation_id, version_number, status, customer_snapshot,
                    total_amount, deposit_percentage, deposit_amount, remaining_amount)
                VALUES (@code, @req, @q, 1, 'PENDING_CONFIRMATION', '{}', 100, 50, 50, 50) RETURNING contract_id
                """, ("code", code + "-C"), ("req", reqId), ("q", quotationId));
            await Insert("""
                INSERT INTO current_contracts(request_id, contract_id) VALUES (@req, @c) RETURNING contract_id
                """, ("req", reqId), ("c", contractId));
            var evSet = await Insert("""
                INSERT INTO contract_document_sets(contract_id, purpose, created_at, created_by)
                VALUES (@c, 'SIGNED_EVIDENCE', CURRENT_TIMESTAMP, @adm) RETURNING id
                """, ("c", contractId), ("adm", adminId));
            await Insert("""
                INSERT INTO contract_document_files(position, set_id, contract_id, storage_key, original_name,
                    content_type, byte_length, sha256, uploaded_at, uploaded_by)
                VALUES (1, @set, @c, @key, 'syn.pdf', 'application/pdf', 1, @hash, CURRENT_TIMESTAMP, @adm) RETURNING id
                """, ("set", evSet), ("c", contractId), ("key", code + "-ev"), ("hash", new string('a', 64)), ("adm", adminId));
            await Insert("""
                UPDATE contract_document_sets SET frozen_at = CURRENT_TIMESTAMP, frozen_by = @adm WHERE id = @set RETURNING id
                """, ("adm", adminId), ("set", evSet));
            var acceptedAt = dbNowUtc;
            await Insert("""
                UPDATE contracts SET accepted_at = @accepted WHERE contract_id = @c RETURNING contract_id
                """, ("accepted", acceptedAt), ("c", contractId));
            await Insert("""
                INSERT INTO contract_signing_records(contract_id, evidence_set_id, recorded_by, recorded_at,
                    completed_signing_at, pages_and_signatures_confirmed)
                VALUES (@c, @set, @adm, @accepted, @accepted, true) RETURNING id
                """, ("c", contractId), ("set", evSet), ("adm", adminId), ("accepted", acceptedAt));
            await using (var actTx = await conn.BeginTransactionAsync())
            {
                await using (var c1 = new NpgsqlCommand("UPDATE contracts SET status = 'ACTIVE' WHERE contract_id = @c", conn, actTx))
                {
                    c1.Parameters.AddWithValue("c", contractId);
                    await c1.ExecuteNonQueryAsync();
                }

                await using (var c2 = new NpgsqlCommand("INSERT INTO contract_email_jobs(contract_id, protected_payload, available_at, created_at) VALUES (@c, 'SYNTHETIC', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)", conn, actTx))
                {
                    c2.Parameters.AddWithValue("c", contractId);
                    await c2.ExecuteNonQueryAsync();
                }

                await actTx.CommitAsync();
            }

            await Insert("""
                INSERT INTO payment_transactions(contract_id, purpose, status, amount_comparison_status,
                    expected_amount, paid_amount, paid_at, provider_reference)
                VALUES (@c, 'DEPOSIT', 'SUCCESS', 'EXACT', 50, 50, CURRENT_TIMESTAMP, @ref) RETURNING payment_transaction_id
                """, ("c", contractId), ("ref", code));

            var initialStatus = status == "FAILED" ? "IN_PROGRESS" : status;
            var plannedEnd = plannedStart.AddHours(6);
            var tripId = await Insert("""
                INSERT INTO trips(trip_code, request_id, current_driver_id, status, planned_start_at, planned_end_at,
                    execution_start_at, execution_completion_at, occupied_until, planning_basis, planning_snapshot, planning_policy_version,
                    actual_start_at, customer_completed_at, completed_at, work_completed_at,
                    work_end_latitude, work_end_longitude, work_end_address, work_end_source)
                VALUES (@code, @req, NULL, @status, @ps, @pe,
                    @ps, @pe, @occ, 'TEST-BASIS', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2,
                    @act, @cc, @comp, @wc, @wlat, @wlng, @waddr, @wsrc) RETURNING trip_id
                """,
                ("code", code),
                ("req", reqId),
                ("status", initialStatus),
                ("ps", plannedStart),
                ("pe", plannedEnd),
                ("occ", plannedEnd.AddMinutes(30)),
                ("act", (object?)actualStart ?? DBNull.Value),
                ("cc", (object?)completedAt ?? DBNull.Value),
                ("comp", (object?)completedAt ?? DBNull.Value),
                ("wc", (object?)completedAt ?? DBNull.Value),
                ("wlat", completedAt.HasValue ? (object)10.85m : DBNull.Value),
                ("wlng", completedAt.HasValue ? (object)106.76m : DBNull.Value),
                ("waddr", completedAt.HasValue ? (object)"Kho cong ty" : DBNull.Value),
                ("wsrc", completedAt.HasValue ? (object)"Company:test-fixture" : DBNull.Value));

            var stopTime = (actualStart ?? plannedStart).AddMinutes(10);

            // 1. Pickup starts IN_SERVICE -> insert cargo results & attachment -> update to COMPLETED.
            var tPick = await Insert("""
                INSERT INTO trip_stops(trip_id, request_stop_id, stop_type, status, planned_sequence, address, latitude, longitude, arrived_at, service_started_at)
                VALUES (@trip, @rs, 'PICKUP', 'IN_SERVICE', 1, @addr, 10.8, 106.7, @at, @at) RETURNING trip_stop_id
                """, ("trip", tripId), ("rs", rPick), ("addr", code + " Pickup 1"), ("at", stopTime));
            await Insert("""
                INSERT INTO stop_cargo_results(trip_stop_id, cargo_lot_id, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg, result_status)
                VALUES (@ts, @lot, 10, 10, 100, 100, 'FULL') RETURNING stop_cargo_result_id
                """, ("ts", tPick), ("lot", lot1Id));
            await Insert("""
                INSERT INTO stop_cargo_results(trip_stop_id, cargo_lot_id, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg, result_status)
                VALUES (@ts, @lot, 10, 10, 100, 100, 'FULL') RETURNING stop_cargo_result_id
                """, ("ts", tPick), ("lot", lot2Id));
            await Insert("""
                INSERT INTO attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
                VALUES (@acc, 'TRIP_STOP', @eid, @name, @path, 'image/jpeg', 123, @hash) RETURNING attachment_id
                """, ("acc", driverAAccountId), ("eid", tPick),
                ("name", $"{code}-p.jpg"), ("path", $"{code}/p.jpg"), ("hash", $"{code}-ph"));
            await Insert("""
                UPDATE trip_stops SET status = 'COMPLETED', completed_at = @at WHERE trip_stop_id = @ts RETURNING trip_stop_id
                """, ("ts", tPick), ("at", stopTime.AddMinutes(5)));

            // 2. Delivery stops follow exact trigger order (results & evidence while IN_SERVICE before terminal UPDATE).
            async Task<long> SeedDeliveryStop(long reqStopId, int seq, string addr, long lotId, string targetStatus, decimal qty, decimal wt, string suffix)
            {
                if (targetStatus == "PENDING")
                {
                    return await Insert("""
                        INSERT INTO trip_stops(trip_id, request_stop_id, stop_type, status, planned_sequence, address, latitude, longitude)
                        VALUES (@trip, @rs, 'DELIVERY', 'PENDING', @seq, @addr, 10.81, 106.71) RETURNING trip_stop_id
                        """, ("trip", tripId), ("rs", reqStopId), ("seq", seq), ("addr", addr));
                }

                var dAt = stopTime.AddMinutes(20 + seq * 10);
                var tsId = await Insert("""
                    INSERT INTO trip_stops(trip_id, request_stop_id, stop_type, status, planned_sequence, address, latitude, longitude, arrived_at, service_started_at)
                    VALUES (@trip, @rs, 'DELIVERY', 'IN_SERVICE', @seq, @addr, 10.81, 106.71, @at, @at) RETURNING trip_stop_id
                    """, ("trip", tripId), ("rs", reqStopId), ("seq", seq), ("addr", addr), ("at", dAt));

                var resStatus = targetStatus == "FAILED" ? "REFUSED" : (targetStatus == "PARTIAL" ? "PARTIAL" : "FULL");
                await Insert("""
                    INSERT INTO stop_cargo_results(trip_stop_id, cargo_lot_id, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg, result_status)
                    VALUES (@ts, @lot, 10, @q, 100, @w, @rs) RETURNING stop_cargo_result_id
                    """, ("ts", tsId), ("lot", lotId), ("q", qty), ("w", wt), ("rs", resStatus));

                if (qty > 0m)
                {
                    await Insert("""
                        INSERT INTO attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
                        VALUES (@acc, 'TRIP_STOP', @eid, @name, @path, 'image/jpeg', 123, @hash) RETURNING attachment_id
                        """, ("acc", driverAAccountId), ("eid", tsId),
                        ("name", $"{code}-{suffix}.jpg"), ("path", $"{code}/{suffix}.jpg"), ("hash", $"{code}-{suffix}h"));
                }

                await Insert("""
                    UPDATE trip_stops SET status = @st, completed_at = @at, failure_reason = @fr WHERE trip_stop_id = @ts RETURNING trip_stop_id
                    """,
                    ("ts", tsId),
                    ("st", targetStatus),
                    ("at", dAt.AddMinutes(5)),
                    ("fr", targetStatus == "FAILED" ? "Khong nhan hang" : (object)DBNull.Value));

                return tsId;
            }

            var tDel1 = await SeedDeliveryStop(rDel1, 2, code + " Del 1", lot1Id, delivery1Status, delivered1Qty, delivered1Wt, "d1");
            var tDel2 = await SeedDeliveryStop(rDel2, 3, code + " Del 2", lot2Id, delivery2Status, delivered2Qty, delivered2Wt, "d2");

            // 3. Trip assignment and FAILED state transition (AFTER all trip_stops/results writes).
            var assignedAt = plannedStart.AddHours(-1);
            if (assignmentKind == "CURRENT")
            {
                await Insert("""
                    INSERT INTO trip_assignments(trip_id, driver_id, is_current, assigned_at, started_at)
                    VALUES (@trip, @drv, true, @assigned, @started) RETURNING trip_assignment_id
                    """, ("trip", tripId), ("drv", driverAId), ("assigned", assignedAt), ("started", (object?)actualStart ?? DBNull.Value));
                await Insert("""
                    UPDATE trips SET current_driver_id = @drv WHERE trip_id = @trip RETURNING trip_id
                    """, ("drv", driverAId), ("trip", tripId));
            }
            else if (assignmentKind == "COMPLETED")
            {
                await Insert("""
                    INSERT INTO trip_assignments(trip_id, driver_id, is_current, assigned_at, started_at, ended_at)
                    VALUES (@trip, @drv, false, @assigned, @started, @ended) RETURNING trip_assignment_id
                    """, ("trip", tripId), ("drv", driverAId), ("assigned", assignedAt), ("started", actualStart!.Value), ("ended", completedAt!.Value));
            }
            else if (assignmentKind == "FAILED")
            {
                await Insert("""
                    INSERT INTO trip_assignments(trip_id, driver_id, is_current, assigned_at, started_at)
                    VALUES (@trip, @drv, true, @assigned, @started) RETURNING trip_assignment_id
                    """, ("trip", tripId), ("drv", driverAId), ("assigned", assignedAt), ("started", actualStart!.Value));
                await Insert("""
                    UPDATE trips SET current_driver_id = @drv WHERE trip_id = @trip RETURNING trip_id
                    """, ("drv", driverAId), ("trip", tripId));

                var incId = await Insert("""
                    INSERT INTO incidents(trip_id, reported_by_account_id, related_driver_id, incident_type, severity, status, description, continuation_status, reported_at)
                    VALUES (@trip, @acc, @drv, 'VEHICLE_BREAKDOWN', 'HIGH', 'OPEN', 'Su co dung chuyen', 'CANNOT_CONTINUE', @at)
                    RETURNING incident_id
                    """, ("trip", tripId), ("acc", driverAAccountId), ("drv", driverAId), ("at", actualStart!.Value.AddMinutes(30)));

                var failedAt = actualStart!.Value.AddHours(1).ToUniversalTime();
                await using var failTx = await conn.BeginTransactionAsync();
                await using (var u1 = new NpgsqlCommand(
                    "UPDATE trips SET status = 'FAILED', failed_at = @at, failed_by_account_id = @adm, failure_incident_id = @inc WHERE trip_id = @trip",
                    conn, failTx))
                {
                    u1.Parameters.AddWithValue("at", failedAt);
                    u1.Parameters.AddWithValue("adm", adminId);
                    u1.Parameters.AddWithValue("inc", incId);
                    u1.Parameters.AddWithValue("trip", tripId);
                    await u1.ExecuteNonQueryAsync();
                }

                await using (var u2 = new NpgsqlCommand(
                    "UPDATE trip_assignments SET is_current = false, ended_at = @at WHERE trip_id = @trip AND is_current = true",
                    conn, failTx))
                {
                    u2.Parameters.AddWithValue("at", failedAt);
                    u2.Parameters.AddWithValue("trip", tripId);
                    await u2.ExecuteNonQueryAsync();
                }

                await failTx.CommitAsync();
            }
            else if (assignmentKind == "REASSIGNED_AWAY")
            {
                var reassignedAt = assignedAt.AddMinutes(10);
                await Insert("""
                    INSERT INTO trip_assignments(trip_id, driver_id, is_current, assigned_at, ended_at, unassigned_at, unassignment_reason)
                    VALUES (@trip, @drv, false, @assigned, @ended, @ended, 'Dieu phoi lai') RETURNING trip_assignment_id
                    """, ("trip", tripId), ("drv", driverAId), ("assigned", assignedAt), ("ended", reassignedAt));
                await Insert("""
                    INSERT INTO trip_assignments(trip_id, driver_id, is_current, assigned_at)
                    VALUES (@trip, @other, true, @assigned) RETURNING trip_assignment_id
                    """, ("trip", tripId), ("other", driverBId), ("assigned", reassignedAt));
                await Insert("""
                    UPDATE trips SET current_driver_id = @other WHERE trip_id = @trip RETURNING trip_id
                    """, ("other", driverBId), ("trip", tripId));
            }

            if (handoverAttachments > 0 && completedAt.HasValue)
            {
                var handoverId = await Insert("""
                    INSERT INTO return_handovers(trip_id, driver_id, status, arrived_at, company_address, company_latitude, company_longitude, location_source)
                    VALUES (@trip, @drv, 'PENDING', @arrived, 'Kho cong ty', 10.85, 106.76, 'test-fixture') RETURNING return_handover_id
                    """, ("trip", tripId), ("drv", driverAId), ("arrived", completedAt.Value.AddMinutes(-5)));
                if (10m - delivered2Qty > 0m)
                {
                    await Insert("""
                        INSERT INTO return_handover_items(return_handover_id, cargo_lot_id, quantity, weight_kg, reason)
                        VALUES (@hid, @lot, @q, @w, 'Khach nhan thieu') RETURNING return_handover_item_id
                        """, ("hid", handoverId), ("lot", lot2Id), ("q", 10m - delivered2Qty), ("w", 100m - delivered2Wt));
                }
                for (var i = 0; i < handoverAttachments; i++)
                {
                    await Insert("""
                        INSERT INTO attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
                        VALUES (@acc, 'RETURN_HANDOVER', @eid, @name, @path, 'image/jpeg', 456, @hash) RETURNING attachment_id
                        """, ("acc", driverAAccountId), ("eid", handoverId),
                        ("name", $"{code}-h{i}.jpg"), ("path", $"{code}/h/{i}.jpg"), ("hash", $"{code}-hh-{i}"));
                }

                await Insert("""
                    UPDATE return_handovers SET status = 'CONFIRMED', handed_over_at = @comp, confirmed_at = @comp
                    WHERE return_handover_id = @hid RETURNING return_handover_id
                    """, ("comp", completedAt.Value), ("hid", handoverId));
            }

            return (tripId, tPick, tDel1, tDel2);
        }

        // Trip 1: Completed Full, right at inclusive 90-day boundary midnight UTC+7 (3 stop + 0 handover = 3 evidence).
        var day90Start = anchor.Day90Start;
        var tripFull = await SeedTrip("TRIP-H1", "COMPLETED", day90Start, day90Start.AddHours(1), day90Start.AddHours(4), null, "COMPLETED",
            delivered1Qty: 10m, delivered1Wt: 100m, delivered2Qty: 10m, delivered2Wt: 100m, handoverAttachments: 0);

        // Trip 2: Completed Partial (lot1 full, lot2 partial -> 6 boxes handed back), 5 days ago (3 stop + 2 handover = 5 evidence).
        var day5 = anchor.Day5;
        var tripPartial = await SeedTrip("TRIP-H2", "COMPLETED", day5, day5.AddMinutes(10), day5.AddHours(3), null, "COMPLETED",
            delivered1Qty: 10m, delivered1Wt: 100m, delivered2Qty: 4m, delivered2Wt: 40m,
            handoverAttachments: 2, delivery2Status: "PARTIAL");

        // Seed TRIP-H4 (activeDayVn AFTERNOON) and TRIP-H5 BEFORE TRIP-H3 (FAILED) so P3106 never blocks TRIP-H4.
        var day0 = new DateTimeOffset(anchor.ActiveDayVn.ToDateTime(new TimeOnly(14, 30)), VietnamOffset);
        var tripActive = await SeedTrip("TRIP-H4", "IN_PROGRESS", day0, day0.AddMinutes(5), null, driverAId, "CURRENT",
            delivery1Status: "PENDING", delivery2Status: "PENDING");

        // Trip 5: Reassigned away to Driver B before departure -> MUST NOT appear in Driver A's history.
        await SeedTrip("TRIP-H5", "ASSIGNED", day0.AddMinutes(5), null, null, driverBId, "REASSIGNED_AWAY",
            delivery1Status: "PENDING", delivery2Status: "PENDING");

        // Trip 3: Failed (None outcome), past non-Sunday AFTERNOON shift (1 pickup stop + 1 handover = 2 evidence).
        var dayFailed = new DateTimeOffset(anchor.FailedDayVn.ToDateTime(new TimeOnly(14, 30)), VietnamOffset);
        var tripFailed = await SeedTrip("TRIP-H3", "FAILED", dayFailed, dayFailed.AddMinutes(5), null, null, "FAILED",
            delivered1Qty: 0m, delivered1Wt: 0m, delivery1Status: "FAILED", delivery2Status: "PENDING", handoverAttachments: 0);

        // Add Trip 3's pending handover and attachment AFTER Trip 4/5 assignments are inserted.
        var failedHandoverId = await Insert("""
            INSERT INTO return_handovers(trip_id, driver_id, status)
            VALUES (@trip, @drv, 'PENDING') RETURNING return_handover_id
            """, ("trip", tripFailed.TripId), ("drv", driverAId));
        await Insert("""
            INSERT INTO attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
            VALUES (@acc, 'RETURN_HANDOVER', @eid, 'TRIP-H3-h0.jpg', 'TRIP-H3/h/0.jpg', 'image/jpeg', 456, 'TRIP-H3-hh-0')
            RETURNING attachment_id
            """, ("acc", driverAAccountId), ("eid", failedHandoverId));

        // Trip 6: Outside default 90-day window (1 second before day90 midnight UTC+7).
        await SeedTrip("TRIP-H6", "COMPLETED", day90Start.AddSeconds(-1), day90Start.AddSeconds(-1), day90Start.AddHours(2), null, "COMPLETED",
            delivered1Qty: 10m, delivered1Wt: 100m, delivered2Qty: 10m, delivered2Wt: 100m);

        var counter = new QueryCountingInterceptor();
        await using var db = CreateContext(owned.ConnectionString, counter);
        var service = CreateExecutionService(db, clock);

        // Validation errors.
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(FromDate: new DateOnly(2026, 12, 20), ToDate: new DateOnly(2026, 12, 10)), default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(Status: "BOGUS"), default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(Page: 0), default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(PageSize: 51), default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(FromDate: new DateOnly(1999, 12, 31)), default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.HistoryAsync(driverAAccountId, new(FromDate: new DateOnly(2024, 1, 1), ToDate: new DateOnly(2026, 1, 1)), default));

        // Early-2000 toDate clamping works without spurious bound error.
        var clamped = await service.HistoryAsync(driverAAccountId, new(ToDate: new DateOnly(2000, 1, 15)), default);
        Assert.Equal(new DateOnly(2000, 1, 1), clamped.EffectiveFromDate);
        Assert.Equal(new DateOnly(2000, 1, 15), clamped.EffectiveToDate);

        // Default 90 inclusive VN days returns Trips 4, 3, 2, 1 (excludes reassigned Trip 5 and out-of-window Trip 6).
        counter.Reset();
        var defaultPage = await service.HistoryAsync(driverAAccountId, new(), default);
        var queryCount = counter.QueryCount;
        Assert.True(queryCount <= 10, $"Expected bounded query count <= 10 without N+1, got {queryCount}.");
        Assert.Equal(todayVn.AddDays(-89), defaultPage.EffectiveFromDate);
        Assert.Equal(todayVn, defaultPage.EffectiveToDate);
        Assert.Equal(4, defaultPage.Total);
        Assert.Equal(["TRIP-H4", "TRIP-H3", "TRIP-H2", "TRIP-H1"], defaultPage.Items.Select(i => i.TripCode));

        // Exact DeliveryOutcome parity with ReadAsync + non-multiplying EvidenceCount + stop counts/addresses.
        var map = defaultPage.Items.ToDictionary(i => i.TripCode);
        Assert.Equal("Full", map["TRIP-H1"].DeliveryOutcome);
        Assert.Equal(3, map["TRIP-H1"].EvidenceCount);
        Assert.Equal(3, map["TRIP-H1"].CompletedStopCount);
        Assert.Equal(3, map["TRIP-H1"].TotalStopCount);
        Assert.Equal("TRIP-H1 Pickup 1", map["TRIP-H1"].FirstPickupAddress);
        Assert.Equal("TRIP-H1 Del 2", map["TRIP-H1"].LastDeliveryAddress);

        Assert.Equal("Partial", map["TRIP-H2"].DeliveryOutcome);
        Assert.Equal(2, map["TRIP-H2"].CompletedStopCount); // Pickup + Del 1 (Del 2 is PARTIAL).
        Assert.Equal(5, map["TRIP-H2"].EvidenceCount); // 3 stop + 2 handover (no join multiplication).

        Assert.Equal("None", map["TRIP-H3"].DeliveryOutcome);
        Assert.Equal(1, map["TRIP-H3"].CompletedStopCount); // Only Pickup completed.
        Assert.Equal(2, map["TRIP-H3"].EvidenceCount); // 1 stop + 1 handover.

        Assert.Equal("Unknown", map["TRIP-H4"].DeliveryOutcome);
        Assert.Equal(1, map["TRIP-H4"].EvidenceCount);

        foreach (var (code, tripId) in new[]
        {
            ("TRIP-H1", tripFull.TripId),
            ("TRIP-H2", tripPartial.TripId),
            ("TRIP-H3", tripFailed.TripId),
            ("TRIP-H4", tripActive.TripId)
        })
        {
            var detail = await service.ReadAsync(driverAAccountId, tripId, default);
            Assert.Equal(detail.DeliveryOutcome, map[code].DeliveryOutcome);
        }

        // ACTIVE filter returns only Assigned|InProgress|Paused|AwaitingReconciliation.
        var activeOnly = await service.HistoryAsync(driverAAccountId, new(Status: "ACTIVE"), default);
        Assert.Equal(["TRIP-H4"], activeOnly.Items.Select(i => i.TripCode));

        // Admin cannot query personal driver history endpoint.
        await Assert.ThrowsAsync<ForbiddenException>(() => service.HistoryAsync(adminId, new(), default));
    }
}
