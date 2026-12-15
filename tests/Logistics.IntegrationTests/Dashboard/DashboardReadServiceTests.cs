using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Logistics.IntegrationTests.Dashboard;

public sealed class DashboardReadServiceTests
{
    internal static GeoApiTests.GeoFactory Factory() => new(configureExtra: services =>
    {
        services.RemoveAll<IHostedService>();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
    });
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T18:00:00Z");
    internal sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    internal static Trip SeedTrip(LogisticsDbContext db, long id, DateTimeOffset start,
        TripStatus status = TripStatus.WaitingAssignment)
    {
        if (!db.Customers.Local.Any(c => c.Id == 100))
            db.Customers.Add(new Customer { Id = 100, CustomerName = "Khách kiểm thử Tổng quan" });
        var request = new TransportRequest { Id = 10000 + id, CustomerId = 100, RequestCode = $"REQ-{id}", Status = TransportRequestStatus.ReadyForDispatch };
        db.TransportRequests.Add(request);
        var trip = new Trip { Id = id, RequestId = request.Id, TripCode = $"TRIP-{id}", Status = status,
            PlannedStartAt = start, CreatedAt = start.AddDays(-10), RowVersion = 7 };
        db.Trips.Add(trip);
        return trip;
    }

    [Fact]
    public async Task TodayUsesVietnamMidnightExclusiveEndAndCalculatedStartInsteadOfCreationTime()
    {
        using var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var start = DateTimeOffset.Parse("2026-12-10T17:00:00Z");
        SeedTrip(db, 1, start.AddTicks(-1));
        SeedTrip(db, 2, start);
        SeedTrip(db, 3, start.AddDays(1).AddTicks(-1), TripStatus.Completed);
        SeedTrip(db, 4, start.AddDays(1));
        SeedTrip(db, 5, start.AddDays(-1)).ExecutionStartAt = start.AddHours(4);
        var deleted = SeedTrip(db, 6, start);
        db.TransportRequests.Local.Single(r => r.Id == deleted.RequestId).DeletedAt = Now;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardReadService(db, new Clock()).ReadAsync();

        Assert.Equal(new DateOnly(2026, 12, 11), result.Date);
        Assert.Equal(3, result.TripsToday);
        Assert.Equal(Now, result.GeneratedAt);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Empty(db.AuditLogs);
    }

    [Fact]
    public async Task WorkingDriversAreDistinctActivePeopleWithCurrentUnfinishedWorkNotFutureBookings()
    {
        using var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.Accounts.AddRange(new Account { Id = 10, Username = "on-leave", Role = AccountRole.Driver },
            new Account { Id = 11, Username = "locked", Role = AccountRole.Driver, Status = AccountStatus.Locked },
            new Account { Id = 12, Username = "future", Role = AccountRole.Driver });
        db.Drivers.AddRange(new Driver { Id = 1, AccountId = 2, FullName = "Đang chạy" },
            new Driver { Id = 2, AccountId = 10, EmploymentStatus = DriverEmploymentStatus.OnLeave },
            new Driver { Id = 3, AccountId = 11 }, new Driver { Id = 4, AccountId = 1 },
            new Driver { Id = 5, AccountId = 12 });
        for (var id = 1; id <= 6; id++)
        {
            var trip = SeedTrip(db, id, Now.AddDays(-1), id == 6 ? TripStatus.Assigned : TripStatus.InProgress);
            trip.ActualStartAt = id == 6 ? null : Now.AddHours(-1);
            var driver = id <= 2 ? 1 : id - 1;
            trip.CurrentDriverId = driver;
            db.TripAssignments.Add(new TripAssignment { Id = id, TripId = id, DriverId = driver, IsCurrent = true });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardReadService(db, new Clock()).ReadAsync();

        Assert.Equal(2, result.ActiveDrivers);
        Assert.Equal(1, result.WorkingDrivers);
        Assert.Equal(0, result.TripsToday);
        Assert.Equal(5, result.OperatingTrips);
        Assert.Equal("Đang chạy", result.Trips.Single(t => t.Id == 1).DriverName);
    }

    [Fact]
    public async Task TotalsAreNotCappedByTheTwentyRowOperatingPreview()
    {
        using var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        for (var id = 1; id <= 120; id++) SeedTrip(db, id, Now);
        for (var id = 121; id <= 145; id++) SeedTrip(db, id, Now, TripStatus.Paused).ActualStartAt = Now;
        await db.SaveChangesAsync();

        var result = await new DashboardReadService(db, new Clock()).ReadAsync();

        Assert.Equal(145, result.TripsToday);
        Assert.Equal(25, result.OperatingTrips);
        Assert.Equal(20, result.Trips.Count);
        Assert.Equal(Enumerable.Range(126, 20).Reverse().Select(i => (long)i), result.Trips.Select(t => t.Id));
    }

    [Fact]
    public async Task ListUsesProcessedStopsWithoutCallingFailuresOrSkippedStopsSuccessfulDeliveries()
    {
        using var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        SeedTrip(db, 1, Now, TripStatus.InProgress).ActualStartAt = Now;
        var finished = SeedTrip(db, 2, Now, TripStatus.InProgress);
        finished.ActualStartAt = Now.AddHours(-1);
        finished.WorkCompletedAt = Now;
        SeedTrip(db, 3, Now, TripStatus.AwaitingReconciliation).ActualStartAt = Now;
        var states = new[] { TripStopStatus.Completed, TripStopStatus.Partial, TripStopStatus.Failed,
            TripStopStatus.Pending, TripStopStatus.Pending, TripStopStatus.InService };
        for (var i = 0; i < states.Length; i++) db.TripStops.Add(new TripStop
            { Id = i + 1, TripId = 1, RequestStopId = i + 1, Status = states[i], SkippedNoCargo = i == 3 });
        await db.SaveChangesAsync();

        var result = await new DashboardReadService(db, new Clock()).ReadAsync();

        var trip = Assert.Single(result.Trips);
        Assert.Equal(1, result.OperatingTrips);
        Assert.Equal(6, trip.TotalStops);
        Assert.Equal(4, trip.ProcessedStops);
        Assert.Equal(1, trip.SkippedStops);
        Assert.Equal("Khách kiểm thử Tổng quan", trip.CustomerName);
        Assert.Null(trip.DriverName);
    }

    [Fact]
    public async Task EmptyDatabaseReturnsRealZerosAndNoDemonstrationRows()
    {
        using var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var result = await new DashboardReadService(db, new Clock()).ReadAsync();
        Assert.Equal(0, result.TripsToday);
        Assert.Equal(0, result.WorkingDrivers);
        Assert.Equal(0, result.ActiveDrivers);
        Assert.Equal(0, result.OperatingTrips);
        Assert.Empty(result.Trips);
    }
}
