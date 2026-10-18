using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Data;
using Npgsql;

namespace Logistics.IntegrationTests.Schedules;

public sealed class WorkScheduleManagementTests
{
    [PostgreSqlFact]
    public async Task ConcurrentHeadersForTheSameWeekCannotBothCommit()
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("LOGISTICS_TEST_DATABASE"));
        Assert.Equal("test_logistics_week1", settings.Database);
        var week = new DateOnly(2300, 1, 1);
        week = week.AddDays(-(((int)week.DayOfWeek + 6) % 7));
        var codeA = "CONC-A-" + Guid.NewGuid().ToString("N")[..12];
        var codeB = "CONC-B-" + Guid.NewGuid().ToString("N")[..12];
        await using var first = new NpgsqlConnection(settings.ConnectionString);
        await using var second = new NpgsqlConnection(settings.ConnectionString);
        await first.OpenAsync();
        await second.OpenAsync();
        await using var tx1 = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var committed = false;
        try
        {
            await using (var insert = new NpgsqlCommand(
                "INSERT INTO public.work_schedules(schedule_code, period_start, period_end) VALUES (@code, @start, @end)",
                first, tx1))
            {
                insert.Parameters.AddWithValue("code", codeA);
                insert.Parameters.AddWithValue("start", week);
                insert.Parameters.AddWithValue("end", week.AddDays(6));
                await insert.ExecuteNonQueryAsync();
            }

            await using var tx2 = await second.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using var contender = new NpgsqlCommand(
                "INSERT INTO public.work_schedules(schedule_code, period_start, period_end) VALUES (@code, @start, @end)",
                second, tx2);
            contender.Parameters.AddWithValue("code", codeB);
            contender.Parameters.AddWithValue("start", week);
            contender.Parameters.AddWithValue("end", week.AddDays(6));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var secondAttempt = contender.ExecuteNonQueryAsync(timeout.Token);
            await Task.Delay(100);
            await tx1.CommitAsync();
            committed = true;
            var error = await Assert.ThrowsAsync<PostgresException>(async () => await secondAttempt);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            await tx2.RollbackAsync();
        }
        finally
        {
            if (!committed) await tx1.RollbackAsync();
            await using var cleanup = new NpgsqlCommand(
                "DELETE FROM public.work_schedules WHERE schedule_code IN (@first, @second)", first);
            cleanup.Parameters.AddWithValue("first", codeA);
            cleanup.Parameters.AddWithValue("second", codeB);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task AssignedTripPreventsMovingItsPublishedShift()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync();
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var driver = new Driver
        {
            AccountId = account.Id, DriverCode = "C" + suffix,
            FullName = "Tài xế có chuyến", Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
            Email = "coverage" + suffix + "@example.test", LicenseNumber = "COVER-" + suffix,
            LicenseExpiresAt = new DateOnly(2100, 1, 1)
        };
        db.Drivers.Add(driver);
        await db.SaveChangesAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            await AssignedTripFixture.CreateAsync(db, fixture.Prefix, driver.Id);
            var shift = await db.WorkScheduleEntries.SingleAsync(e => e.DriverId == driver.Id);
            shift.StartAt = shift.StartAt.AddDays(1);
            shift.EndAt = shift.EndAt.AddDays(1);
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal("P1282", (error.InnerException as PostgresException)?.SqlState);
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    [PostgreSqlFact]
    public async Task DraftIsNeverEmptyAndPublishedWeekIsVisibleOnlyToItsDriver()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account = await fixture.AccountAsync();
        var outsider = await fixture.AccountAsync();
        var week = RandomFutureMonday();
        var lateWeek = week.AddDays(7);
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
        var reader = scope.ServiceProvider.GetRequiredService<IWorkScheduleReadService>();
        var adminId = await fixture.AdminIdAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var driver = new Driver
        {
            AccountId = account.Id, DriverCode = "T" + suffix,
            FullName = "Tài xế kiểm thử", Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
            Email = suffix + "@example.test", LicenseNumber = "TEST-" + suffix,
            LicenseExpiresAt = new DateOnly(2200, 1, 1)
        };
        var otherDriver = new Driver
        {
            AccountId = outsider.Id, DriverCode = "U" + suffix,
            FullName = "Tài xế khác", Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
            Email = "other" + suffix + "@example.test", LicenseNumber = "OTHER-" + suffix,
            LicenseExpiresAt = new DateOnly(2200, 1, 1)
        };
        db.Drivers.AddRange(driver, otherDriver);
        await db.SaveChangesAsync();

        try
        {
            await Assert.ThrowsAsync<BadRequestException>(() => writer.CreateAsync(
                new CreateWorkScheduleRequest(week, []), adminId));
            Assert.False(await db.WorkSchedules.AnyAsync(s => s.PeriodStart == week));

            var first = Shift(driver.Id, week, 6);
            var draft = await writer.CreateAsync(new CreateWorkScheduleRequest(week, [first]), adminId);
            Assert.Equal("DRAFT", draft.Schedule?.Status);
            Assert.Single(draft.Entries);
            Assert.Null((await reader.GetMyPublishedWeekAsync(account.Id, week)).Schedule);
            await Assert.ThrowsAsync<ConflictException>(() => writer.CreateAsync(
                new CreateWorkScheduleRequest(week, [first]), adminId));
            db.ChangeTracker.Clear(); // A real API request uses a fresh DbContext.

            var id = draft.Schedule!.Id;
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(id,
                new AddWorkScheduleEntryRequest(Shift(driver.Id, week, 14)), adminId)); // only 0 hours of rest
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(id,
                new AddWorkScheduleEntryRequest(Shift(driver.Id, week.AddDays(5), 22)), adminId)); // Saturday night crosses Sunday
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(id,
                new AddWorkScheduleEntryRequest(Shift(driver.Id, week.AddDays(6), 6)), adminId)); // Sunday is closed
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.DeleteEntryAsync(
                id, draft.Entries[0].Id, new DeleteWorkScheduleEntryRequest(draft.Entries[0].RowVersion), adminId));
            db.ChangeTracker.Clear();
            Assert.Single((await reader.GetWeekAsync(week)).Entries);

            var published = await writer.PublishAsync(id,
                new PublishWorkScheduleRequest(draft.Schedule.RowVersion), adminId);
            Assert.Equal("PUBLISHED", published.Schedule?.Status);
            Assert.Single((await reader.GetMyPublishedWeekAsync(account.Id, week)).Entries);
            Assert.Empty((await reader.GetMyPublishedWeekAsync(outsider.Id, week)).Entries);

            var next = Shift(driver.Id, week.AddDays(2), 6);
            await Assert.ThrowsAsync<BadRequestException>(() => writer.UpdateEntryAsync(id, draft.Entries[0].Id,
                new UpdateWorkScheduleEntryRequest(draft.Entries[0].RowVersion, next), adminId));
            db.ChangeTracker.Clear();
            var updated = await writer.UpdateEntryAsync(id, draft.Entries[0].Id,
                new UpdateWorkScheduleEntryRequest(draft.Entries[0].RowVersion, next, "Điều chỉnh ca theo yêu cầu"), adminId);
            Assert.Equal(next.StartAt, updated.Entries.Single().StartAt);
            Assert.Equal("Điều chỉnh ca theo yêu cầu", await db.AuditLogs.AsNoTracking()
                .Where(x => x.Action == "SCHEDULE_ENTRY_UPDATED" && x.EntityId == draft.Entries[0].Id)
                .OrderByDescending(x => x.Id).Select(x => x.Reason).FirstAsync());

            var laterDraft = await writer.CreateAsync(new CreateWorkScheduleRequest(
                lateWeek, [Shift(driver.Id, lateWeek, 6)]), adminId);
            var deadline = new DateTimeOffset(lateWeek.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
            fixture.Clock.Advance(deadline.ToUniversalTime() - fixture.Clock.GetUtcNow());
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.PublishAsync(
                laterDraft.Schedule!.Id,
                new PublishWorkScheduleRequest(laterDraft.Schedule.RowVersion), adminId));
        }
        finally
        {
            await db.WorkScheduleEntries.Where(e => e.WorkSchedule.PeriodStart == week
                || e.WorkSchedule.PeriodStart == lateWeek).ExecuteDeleteAsync();
            await db.WorkSchedules.Where(s => s.PeriodStart == week || s.PeriodStart == lateWeek).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task HolidayDayOffSplitsByWeekAndRejectsMissingWeekOrConflictingShiftAtomically()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        var account1 = await fixture.AccountAsync();
        var account2 = await fixture.AccountAsync();
        var week = RandomFutureMonday();
        var nextWeek = week.AddDays(7);
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
        var adminId = await fixture.AdminIdAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var driver1 = new Driver
        {
            AccountId = account1.Id, DriverCode = "H" + suffix, FullName = "Lái xe lễ A",
            Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
            Email = "holiday-a" + suffix + "@example.test", LicenseNumber = "HOL-A-" + suffix,
            LicenseExpiresAt = new DateOnly(2200, 1, 1)
        };
        var driver2 = new Driver
        {
            AccountId = account2.Id, DriverCode = "J" + suffix, FullName = "Lái xe lễ B",
            Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
            Email = "holiday-b" + suffix + "@example.test", LicenseNumber = "HOL-B-" + suffix,
            LicenseExpiresAt = new DateOnly(2200, 1, 1)
        };
        db.Drivers.AddRange(driver1, driver2);
        await db.SaveChangesAsync();

        try
        {
            var first = await writer.CreateAsync(new CreateWorkScheduleRequest(
                week, [Shift(driver1.Id, week, 6)]), adminId);
            var request = new CreateScheduleDayOffRequest(
                week.AddDays(6), nextWeek.AddDays(1), null, true, "Nghỉ lễ kiểm thử", "Nghỉ lễ kiểm thử");
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.CreateDayOffAsync(request, adminId));
            Assert.False(await db.WorkScheduleEntries.AnyAsync(e => e.EntryType == ScheduleEntryType.DayOff
                && e.WorkSchedule.PeriodStart == week));
            db.ChangeTracker.Clear();

            await writer.CreateAsync(new CreateWorkScheduleRequest(
                nextWeek, [Shift(driver1.Id, nextWeek.AddDays(3), 6)]), adminId);
            var conflicting = request with { StartDate = week, EndDate = nextWeek };
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.CreateDayOffAsync(conflicting, adminId));
            Assert.False(await db.WorkScheduleEntries.AnyAsync(e => e.EntryType == ScheduleEntryType.DayOff
                && (e.WorkSchedule.PeriodStart == week || e.WorkSchedule.PeriodStart == nextWeek)));
            db.ChangeTracker.Clear();

            await writer.PublishAsync(first.Schedule!.Id,
                new PublishWorkScheduleRequest(first.Schedule.RowVersion), adminId);
            await Assert.ThrowsAsync<BadRequestException>(() => writer.CreateDayOffAsync(request with { Reason = null }, adminId));
            db.ChangeTracker.Clear();

            var result = await writer.CreateDayOffAsync(request, adminId);
            Assert.True(result.CreatedEntries >= 4);
            Assert.Equal(0, result.CreatedEntries % 2);
            Assert.Equal([week, nextWeek], result.WeekStarts);
            foreach (var driverId in new[] { driver1.Id, driver2.Id })
                Assert.Equal(2, await db.WorkScheduleEntries.CountAsync(e => e.DriverId == driverId
                    && e.EntryType == ScheduleEntryType.DayOff
                    && (e.WorkSchedule.PeriodStart == week || e.WorkSchedule.PeriodStart == nextWeek)));
            var firstHoliday = await db.WorkScheduleEntries.AsNoTracking()
                .SingleAsync(e => e.WorkSchedule.PeriodStart == week
                    && e.DriverId == driver1.Id && e.EntryType == ScheduleEntryType.DayOff);
            Assert.Equal(new TimeSpan(0), firstHoliday.StartAt.ToOffset(TimeSpan.FromHours(7)).TimeOfDay);
            Assert.Equal(TimeSpan.TicksPerDay - 10,
                firstHoliday.EndAt.ToOffset(TimeSpan.FromHours(7)).TimeOfDay.Ticks);
            Assert.Equal("Nghỉ lễ kiểm thử", await db.AuditLogs.AsNoTracking()
                .Where(a => a.Action == "SCHEDULE_DAY_OFF_ADDED" && a.EntityId == firstHoliday.Id)
                .Select(a => a.Reason).SingleAsync());
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(first.Schedule.Id,
                new AddWorkScheduleEntryRequest(new WorkScheduleEntryInput(driver2.Id, "DAY_OFF", null,
                    new DateTimeOffset(week.AddDays(2).ToDateTime(new TimeOnly(8, 0)), TimeSpan.FromHours(7)),
                    new DateTimeOffset(week.AddDays(2).ToDateTime(new TimeOnly(18, 0)), TimeSpan.FromHours(7)), null),
                    "Thử ngày nghỉ không trọn ngày"), adminId));
        }
        finally
        {
            await db.WorkScheduleEntries.Where(e => e.WorkSchedule.PeriodStart == week
                || e.WorkSchedule.PeriodStart == nextWeek).ExecuteDeleteAsync();
            await db.WorkSchedules.Where(s => s.PeriodStart == week || s.PeriodStart == nextWeek).ExecuteDeleteAsync();
        }
    }

    private static DateOnly RandomFutureMonday()
    {
        var day = new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 10000));
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    private static WorkScheduleEntryInput Shift(long driverId, DateOnly date, int startHour)
    {
        var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(startHour, 0)), TimeSpan.FromHours(7));
        return new WorkScheduleEntryInput(driverId, "SHIFT",
            startHour switch { 6 => "MORNING", 14 => "AFTERNOON", _ => "NIGHT" },
            start, start.AddHours(8), null);
    }
}
