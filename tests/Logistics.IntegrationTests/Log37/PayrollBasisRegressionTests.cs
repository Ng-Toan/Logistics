using System.Data.Common;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Payroll;
using Logistics.Infrastructure.Payroll;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Logistics.IntegrationTests.Log37;

public sealed partial class DriverPayrollTests
{
    private static async Task<DriverPayrollDetail> ReviewedOctober(DriverPayrollService payroll)
    {
        await SetInitialSalaryAsync(payroll);
        await payroll.SaveDraftAsync(1, October, new(176, null), 1, default);
        await payroll.ConfirmWeekAsync(1, October, new(2026, 10, 19), 1, default);
        return await payroll.ConfirmWeekAsync(1, October, new(2026, 10, 26), 1, default);
    }

    [DbUpFact]
    public async Task HiringDateChangeRejectsTheReviewed920000AndFresh520000CanBeApproved()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var service = new DriverPayrollService(db, new TestClock());
        var reviewed = await ReviewedOctober(service);
        Assert.Equal(920000m, reviewed.Amounts!.GrossVnd);
        var audits = await db.AuditLogs.CountAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE public.drivers SET hired_at=DATE '2026-10-25' WHERE driver_id=1");
        var error = await Assert.ThrowsAsync<ConflictException>(() => TransitionAsync(service, reviewed, "APPROVED"));
        Assert.Contains("Căn cứ", error.Message);
        Assert.Equal(audits, await db.AuditLogs.CountAsync());
        var fresh = await service.DetailAsync(1, October, default);
        Assert.Equal(reviewed.Header.StatementVersion, fresh.Header.StatementVersion);
        Assert.NotEqual(reviewed.CalculationBasis, fresh.CalculationBasis);
        Assert.Equal(520000m, fresh.Amounts!.GrossVnd);
        var approved = await TransitionAsync(service, fresh, "APPROVED");
        Assert.Equal("APPROVED", approved.Header.Status); Assert.Equal(520000m, approved.Amounts!.GrossVnd);
    }

    [DbUpFact]
    public async Task AllConsumedSourcesInvalidateApprovalEvenWithoutAStatementVersionChange()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var service = new DriverPayrollService(db, new TestClock());
        await ReviewedOctober(service);
        string[] changes = [
            "UPDATE driver_salary_rates SET monthly_vnd=monthly_vnd+100000 WHERE driver_id=1",
            "UPDATE driver_salary_rates SET night_premium_rate=0.5 WHERE driver_id=1",
            "UPDATE driver_attendance SET work_end=work_end-interval '1 hour',version=version+1",
            "UPDATE work_schedule_entries SET start_at=start_at+interval '1 day',end_at=end_at+interval '1 day' WHERE driver_id=1 AND start_at=TIMESTAMPTZ '2026-10-19 06:00+07'",
            "UPDATE driver_payroll_statements SET standard_hours=175 WHERE driver_id=1",
            "UPDATE drivers SET employment_status='TERMINATED', terminated_at=DATE '2026-10-22' WHERE driver_id=1"
        ];
        foreach (var sql in changes)
        {
            var reviewed = await service.DetailAsync(1, October, default);
            await db.Database.ExecuteSqlRawAsync(sql);
            var fresh = await service.DetailAsync(1, October, default);
            Assert.NotEqual(reviewed.CalculationBasis, fresh.CalculationBasis);
            await Assert.ThrowsAsync<ConflictException>(() => TransitionAsync(service, reviewed, "APPROVED"));
            Assert.Equal("DRAFT", fresh.Header.Status);
        }
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "DRIVER_PAYROLL_APPROVED"));
    }

    private sealed class ApprovalGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("SET status='APPROVED'"))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }

    [DbUpFact]
    public async Task SourceWritesCannotSlipBetweenVerificationAndApprovalCommit()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var setup = await PrepareAsync(database);
        var reviewed = await ReviewedOctober(new(setup, new TestClock()));
        var gate = new ApprovalGate();
        await using var approving = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(database.ConnectionString).AddInterceptors(gate).Options);
        var approval = TransitionAsync(new(approving, new TestClock()), reviewed, "APPROVED");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await using var writer = new NpgsqlConnection(database.ConnectionString); await writer.OpenAsync();
            await new NpgsqlCommand("SET lock_timeout='150ms'", writer).ExecuteNonQueryAsync();
            foreach (var sql in new[] {
                "UPDATE drivers SET hired_at=DATE '2026-10-25' WHERE driver_id=1",
                "UPDATE driver_salary_rates SET monthly_vnd=9000000 WHERE driver_id=1",
                "UPDATE driver_payroll_statements SET standard_hours=175 WHERE driver_id=1",
                "UPDATE driver_attendance SET version=version+1",
                "UPDATE work_schedule_entries SET note='Synthetic concurrent edit' WHERE driver_id=1",
                "UPDATE work_schedules SET schedule_code=schedule_code WHERE period_start=DATE '2026-10-19'" })
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand(sql, writer).ExecuteNonQueryAsync());
                Assert.Equal("55P03", error.SqlState);
            }
        }
        finally { gate.Release.TrySetResult(); }
        Assert.Equal(920000m, (await approval).Amounts!.GrossVnd);
    }
}
