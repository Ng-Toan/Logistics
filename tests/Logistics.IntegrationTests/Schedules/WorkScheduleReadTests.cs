using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Logistics.IntegrationTests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Schedules;

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class WorkScheduleReadTests
{
    [Fact]
    public async Task ScheduleWriteRequiresAdminAndPersonalReadRequiresDriver()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        using var anonymousWrite = await client.PostAsJsonAsync("/api/work-schedules",
            new { weekStart = "2099-01-05", entries = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousWrite.StatusCode);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        using var driverWrite = await client.PostAsJsonAsync("/api/work-schedules",
            new { weekStart = "2099-01-05", entries = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, driverWrite.StatusCode);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using var adminPersonalRead = await client.GetAsync("/api/driver/me/work-schedules/week?date=2099-01-05");
        Assert.Equal(HttpStatusCode.Forbidden, adminPersonalRead.StatusCode);
    }

    [Fact]
    public async Task AdminCanReadEmptyWeekThroughAuthorizedApi()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var response = await client.GetAsync("/api/work-schedules/week?date=2099-01-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var week = await response.Content.ReadFromJsonAsync<WorkScheduleWeekResponse>();
        Assert.NotNull(week);
        Assert.Equal(DayOfWeek.Monday, week.WeekStart.DayOfWeek);
        Assert.Null(week.Schedule);
        Assert.Empty(week.Entries);
    }

    [PostgreSqlFact]
    public async Task WeekWithoutScheduleReturnsMondayToSundayAndNoEntries()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        await using var scope = fixture.Scope();
        var service = scope.ServiceProvider.GetRequiredService<IWorkScheduleReadService>();
        await using var reserved = await ScheduleWeekReservation.CreateAsync(
            scope.ServiceProvider.GetRequiredService<LogisticsDbContext>());
        var week = await service.GetWeekAsync(reserved.Week);

        Assert.Equal(DayOfWeek.Monday, week.WeekStart.DayOfWeek);
        Assert.Equal(week.WeekStart.AddDays(6), week.WeekEnd);
        Assert.Null(week.Schedule);
        Assert.Empty(week.Entries);
    }

    [PostgreSqlFact]
    public async Task MidweekScheduleIsRejectedByWeeklyDatabaseConstraint()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var monday = await ScheduleWeekReservation.InTransactionAsync(db);
            db.WorkSchedules.Add(new WorkSchedule
            {
                ScheduleCode = "TEST-" + Guid.NewGuid().ToString("N")[..12],
                PeriodStart = monday.AddDays(1),
                PeriodEnd = monday.AddDays(6),
                Status = WorkScheduleStatus.Draft
            });
            await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    [PostgreSqlFact]
    public async Task TwoHeadersWithDifferentCodesForOneWeekAreRejectedByDatabase()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var monday = await ScheduleWeekReservation.InTransactionAsync(db);
            db.WorkSchedules.Add(new WorkSchedule
            {
                ScheduleCode = "TEST-A-" + Guid.NewGuid().ToString("N")[..10],
                PeriodStart = monday, PeriodEnd = monday.AddDays(6)
            });
            await db.SaveChangesAsync();
            db.WorkSchedules.Add(new WorkSchedule
            {
                ScheduleCode = "TEST-B-" + Guid.NewGuid().ToString("N")[..10],
                PeriodStart = monday, PeriodEnd = monday.AddDays(6)
            });
            await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    [PostgreSqlFact]
    public async Task DraftWeekReadsRealDriverShiftAndLeave_FromPostgreSql()
    {
        await using var fixture = await WeekOneDatabase.CreateAsync();
        await using var scope = fixture.Scope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var monday = await ScheduleWeekReservation.InTransactionAsync(db);
            var unique = Guid.NewGuid().ToString("N");
            var account = new Account
            {
                Username = "schedule-test-" + unique,
                PasswordHash = new string('x', 60),
                Role = AccountRole.Driver,
                Status = AccountStatus.Active,
                MustChangePassword = false
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync();

            var driver = new Driver
            {
                AccountId = account.Id,
                DriverCode = "T" + unique[..12],
                FullName = "Tài xế kiểm thử lịch",
                Phone = "09" + Random.Shared.NextInt64(10000000, 99999999),
                LicenseNumber = "TEST-" + unique[..12],
                LicenseExpiresAt = new DateOnly(2100, 1, 1)
            };
            db.Drivers.Add(driver);
            var schedule = new WorkSchedule
            {
                ScheduleCode = "TEST-" + unique[..12],
                PeriodStart = monday,
                PeriodEnd = monday.AddDays(6),
                Status = WorkScheduleStatus.Draft
            };
            db.WorkSchedules.Add(schedule);
            await db.SaveChangesAsync();

            DateTimeOffset At(DateOnly day, int hour) =>
                new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(7)).ToUniversalTime();
            db.WorkScheduleEntries.AddRange(
                new WorkScheduleEntry
                {
                    WorkScheduleId = schedule.Id, DriverId = driver.Id,
                    EntryType = ScheduleEntryType.Shift, ShiftType = ShiftType.Morning,
                    StartAt = At(monday, 6), EndAt = At(monday, 14)
                },
                new WorkScheduleEntry
                {
                    WorkScheduleId = schedule.Id, DriverId = driver.Id,
                    EntryType = ScheduleEntryType.Leave,
                    StartAt = At(monday.AddDays(2), 0), EndAt = At(monday.AddDays(3), 0)
                });
            await db.SaveChangesAsync();

            var week = await scope.ServiceProvider.GetRequiredService<IWorkScheduleReadService>()
                .GetWeekAsync(monday.AddDays(3));

            Assert.Equal(monday, week.WeekStart);
            Assert.Equal("DRAFT", week.Schedule?.Status);
            Assert.Equal(schedule.Id, week.Schedule?.Id);
            Assert.Collection(week.Entries.OrderBy(x => x.StartAt),
                shift =>
                {
                    Assert.Equal(driver.Id, shift.DriverId);
                    Assert.Equal(driver.DriverCode, shift.DriverCode);
                    Assert.Equal("SHIFT", shift.EntryType);
                    Assert.Equal("MORNING", shift.ShiftType);
                },
                leave =>
                {
                    Assert.Equal("LEAVE", leave.EntryType);
                    Assert.Null(leave.ShiftType);
                });
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }
}
