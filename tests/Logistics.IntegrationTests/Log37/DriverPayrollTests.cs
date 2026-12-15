using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Payroll;
using Logistics.Infrastructure.Payroll;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Schedules;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Log37;

public sealed partial class DriverPayrollTests
{
    private static readonly DateOnly October = new(2026, 10, 1);
    private static readonly DateOnly November = new(2026, 11, 1);
    private static readonly DateOnly December = new(2026, 12, 1);
    private static readonly DateOnly January = new(2027, 1, 1);
    private static readonly DateOnly CrossMonthWeek = new(2026, 11, 30);

    [DbUpFact]
    public async Task AConfirmedNightShiftCountsTwoHoursInNovemberAndSixInDecember()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var payroll = new DriverPayrollService(db, new TestClock());
        await SetInitialSalaryAsync(payroll);

        await payroll.SaveDraftAsync(1, November, new(176, null), 1, default);
        await payroll.SaveDraftAsync(1, December, new(176, null), 1, default);
        var november = await payroll.ConfirmWeekAsync(1, November, CrossMonthWeek, 1, default);
        var december = await payroll.DetailAsync(1, December, default);

        Assert.True(Assert.Single(november.Attendance).Confirmed);
        Assert.True(Assert.Single(december.Attendance).Confirmed);
        Assert.Equal(Assert.Single(november.Attendance).EntryId, Assert.Single(december.Attendance).EntryId);
        AssertAmounts(november, 2, 0, 2, 100_000, 30_000, 130_000);
        AssertAmounts(december, 6, 0, 6, 300_000, 90_000, 390_000);
    }

    [DbUpFact]
    public async Task PaidLeaveKeepsBasePayButOnlyActualWorkEarnsNightPremium()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var payroll = new DriverPayrollService(db, new TestClock());
        await SetInitialSalaryAsync(payroll);

        await payroll.SaveDraftAsync(1, October, new(176, null), 1, default);
        var october = await payroll.ConfirmWeekAsync(1, October, new(2026, 10, 19), 1, default);
        var night = Assert.Single(october.Attendance, r => r.Shift == "Night");
        var paidLeave = new SavePayrollAttendance(night.EntryId, night.WorkDate, night.ScheduleVersion, night.Version,
            null, null, night.From, night.To, "Nghỉ có lương");
        october = await payroll.SaveAttendanceAsync(1, October, paidLeave, 1, default);

        AssertAmounts(october, 8, 8, 0, 800_000, 0, 800_000);
        await Assert.ThrowsAsync<ConflictException>(() => payroll.SaveAttendanceAsync(1, October, paidLeave, 1, default));

        var unpaid = paidLeave with { Version = Assert.Single(october.Attendance, r => r.Shift == "Night").Version,
            PaidLeaveStart = null, PaidLeaveEnd = null, Reason = "Nghỉ không lương" };
        october = await payroll.SaveAttendanceAsync(1, October, unpaid, 1, default);
        AssertAmounts(october, 8, 0, 0, 400_000, 0, 400_000);
    }

    [DbUpFact]
    public async Task IncompleteOrUnfinishedMonthCannotBeApprovedEvenWithADraft()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var payroll = new DriverPayrollService(db, new TestClock());
        await SetInitialSalaryAsync(payroll);

        var november = await payroll.SaveDraftAsync(1, November, new(176, null), 1, default);
        Assert.Equal("DRAFT", november.Header.Status);
        Assert.Equal(0, november.Header.Confirmed);
        await Assert.ThrowsAsync<BadRequestException>(() => TransitionAsync(payroll, november, "APPROVED"));
        await payroll.ConfirmWeekAsync(1, November, CrossMonthWeek, 1, default);
        var december = await payroll.SaveDraftAsync(1, December, new(176, null), 1, default);
        Assert.Equal(december.Header.AttendanceCount, december.Header.Confirmed);
        await Assert.ThrowsAsync<BadRequestException>(() => TransitionAsync(payroll, december, "APPROVED"));
    }

    [DbUpFact]
    public async Task PaidStatementKeepsItsAmountAndRepeatedSupplementCreatesOneRecord()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var payroll = new DriverPayrollService(db, new TestClock());
        await SetInitialSalaryAsync(payroll);

        var draft = await payroll.SaveDraftAsync(1, November, new(176, null), 1, default);
        var confirmed = await payroll.ConfirmWeekAsync(1, November, CrossMonthWeek, 1, default);
        await Assert.ThrowsAsync<ConflictException>(() => TransitionAsync(payroll, draft, "APPROVED"));
        var approved = await TransitionAsync(payroll, confirmed, "APPROVED");
        await Assert.ThrowsAsync<BadRequestException>(() => TransitionAsync(payroll, approved, "DRAFT"));
        var reopened = await TransitionAsync(payroll, approved, "DRAFT", "Kiểm tra lại công");
        Assert.Equal("DRAFT", reopened.Header.Status);
        var paid = await TransitionAsync(payroll, await TransitionAsync(payroll, reopened, "APPROVED"), "PAID");
        await Assert.ThrowsAsync<ConflictException>(() => TransitionAsync(payroll, paid, "DRAFT", "Đã trả"));
        var december = await payroll.DetailAsync(1, December, default);
        Assert.False(Assert.Single(december.Attendance).CanEdit);

        var supplement = new AddPayrollSupplement(25_000, "Bổ sung đã thanh toán", Guid.NewGuid());
        await payroll.SupplementAsync(1, November, supplement, 1, default);
        var reloaded = await payroll.SupplementAsync(1, November, supplement, 1, default);
        Assert.Equal(25_000m, Assert.Single(reloaded.Supplements).AmountVnd);
        Assert.Equal(130_000m, reloaded.Amounts?.GrossVnd);
        await Assert.ThrowsAsync<ConflictException>(() => payroll.SupplementAsync(1, November, supplement with { AmountVnd = 26_000 }, 1, default));
        var protectedSnapshot = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.driver_payroll_statements SET standard_hours=160 WHERE statement_id={reloaded.Header.StatementId}"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, protectedSnapshot.SqlState);
    }

    [DbUpFact]
    public async Task SalaryChangesStartNextMonthAndPriorMonthsUseThePriorRate()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var payroll = new DriverPayrollService(db, new TestClock());
        await SetInitialSalaryAsync(payroll);

        await Assert.ThrowsAsync<BadRequestException>(() => payroll.SetSalaryAsync(1, December, new(December, 10_000_000), 1, default));
        await payroll.SetSalaryAsync(1, January, new(January, 10_000_000), 1, default);
        var dec = await payroll.SaveDraftAsync(1, December, new(176, null), 1, default);
        var jan = await payroll.SaveDraftAsync(1, January, new(176, null), 1, default);
        Assert.Equal(8_800_000m, dec.Amounts?.MonthlyVnd);
        Assert.Equal(10_000_000m, jan.Amounts?.MonthlyVnd);
    }

    [DbUpFact]
    public async Task WeeklyScheduleRejectsTwoDifferentShiftsForTheSameDriver()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var clock = new TestClock();
        var schedule = new WorkScheduleWriteService(db, new WorkScheduleReadService(db), clock);
        var vietnam = TimeSpan.FromHours(7);
        var monday = new DateTimeOffset(2027, 1, 4, 6, 0, 0, vietnam);
        var tuesday = new DateTimeOffset(2027, 1, 5, 14, 0, 0, vietnam);
        var week = new DateOnly(2027, 1, 4);

        await Assert.ThrowsAsync<BusinessRuleException>(() => schedule.CreateAsync(new(week,
            [new(1, "SHIFT", "MORNING", monday, monday.AddHours(8), null),
             new(1, "SHIFT", "AFTERNOON", tuesday, tuesday.AddHours(8), null)]), 1));
        Assert.False(await db.WorkSchedules.AnyAsync(s => s.PeriodStart == week));
    }

    private static Task<DriverPayrollDetail> SetInitialSalaryAsync(DriverPayrollService service) =>
        service.SetSalaryAsync(1, October, new(October, 8_800_000), 1, default);

    private static Task<DriverPayrollDetail> TransitionAsync(DriverPayrollService service, DriverPayrollDetail current,
        string target, string? reason = null) => service.ChangeStateAsync(1, current.Month,
            new(current.Header.StatementVersion!.Value, reason, current.CalculationBasis), target, 1, default);

    private static void AssertAmounts(DriverPayrollDetail detail, decimal worked, decimal paidLeave, decimal night,
        decimal basic, decimal premium, decimal gross)
    {
        var amount = Assert.IsType<PayrollAmounts>(detail.Amounts);
        Assert.Equal(50_000m, amount.HourlyVnd);
        Assert.Equal(worked, amount.WorkedHours);
        Assert.Equal(paidLeave, amount.PaidLeaveHours);
        Assert.Equal(night, amount.NightHours);
        Assert.Equal(basic, amount.BaseVnd);
        Assert.Equal(premium, amount.NightVnd);
        Assert.Equal(gross, amount.GrossVnd);
    }

    private static async Task<LogisticsDbContext> PrepareAsync(DatabaseMigrationTests.OwnedDatabase database)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(database.ConnectionString).Options);
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO public.accounts(username,password_hash,role,must_change_password)
                VALUES ('log37-test-admin',repeat('x',60),'ADMIN',false),('log37-test-driver',repeat('x',60),'DRIVER',false);
                INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,hired_at)
                SELECT account_id,'DRV-LOG37','Test Driver','0901234567','TEST-LOG37','2030-01-01','2026-10-15'
                FROM public.accounts WHERE username='log37-test-driver';

                INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at)
                SELECT 'LOG37-' || week::date,week::date,week::date+6,'PUBLISHED',week::date-1
                FROM generate_series(DATE '2026-10-12', DATE '2026-12-28', INTERVAL '7 days') AS week;

                INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
                SELECT work_schedule_id,driver_id,'SHIFT', fixture.shift, fixture.start_at, fixture.start_at + INTERVAL '8 hours'
                FROM public.work_schedules
                CROSS JOIN public.drivers
                JOIN (VALUES (DATE '2026-10-19','MORNING',TIMESTAMPTZ '2026-10-19 06:00+07'),
                             (DATE '2026-10-26','NIGHT',TIMESTAMPTZ '2026-10-30 22:00+07'),
                             (DATE '2026-11-30','NIGHT',TIMESTAMPTZ '2026-11-30 22:00+07')) AS fixture(week_start,shift,start_at)
                ON fixture.week_start=period_start
                WHERE driver_code='DRV-LOG37';
                """);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    }
}
