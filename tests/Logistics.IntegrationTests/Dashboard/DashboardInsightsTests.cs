using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Logistics.IntegrationTests.Dashboard.DashboardReadServiceTests;

namespace Logistics.IntegrationTests.Dashboard;

public sealed class DashboardInsightsTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);
    private sealed class Evidence : IDashboardCompletionReader
    {
        public Dictionary<long, RequestFulfillment> Items = [];
        public Task<IReadOnlyDictionary<long, RequestFulfillment>> ReadAsync(long[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<long, RequestFulfillment>>(Items.Where(p => ids.Contains(p.Key)).ToDictionary());
    }
    private static RequestFulfillment Fulfilled(long root, long contract, params long[] trips) => new()
    {
        RootRequestId = root, RootStatus = "COMPLETED", RootExpectedStatus = "COMPLETED",
        CurrentContractId = contract, CurrentContractActive = true, RootStarted = true,
        RootObligationsComplete = true, RootTripsCompleted = true,
        Executions = trips.Select((id, i) => new FulfillmentExecution(root + i, $"REQ-{i}", "COMPLETED", i > 0,
            id, $"TRIP-{id}", "Completed", "Full", true, true)).ToArray()
    };
    private static void ContractFor(LogisticsDbContext db, Trip trip, long id, decimal total)
    {
        db.TransportRequests.Local.Single(r => r.Id == trip.RequestId).Status = TransportRequestStatus.Completed;
        db.Contracts.Add(new Contract { Id = id, RequestId = trip.RequestId, ContractNumber = $"CON-{id}",
            Status = ContractStatus.Active, AcceptedAt = Now.AddDays(-10), TotalAmount = total,
            CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}") });
        db.CurrentContractRecords.Add(new CurrentContract { RequestId = trip.RequestId, ContractId = id });
    }
    private static TripStop Stop(LogisticsDbContext db, Trip trip, long id, TripStopStatus status,
        DateTimeOffset? done, DateTimeOffset? deadline, bool skipped = false, StopType type = StopType.Delivery)
    {
        db.RequestStops.Add(new RequestStop { Id = id, RequestId = trip.RequestId, StopType = type, WindowEndAt = deadline });
        var stop = new TripStop { Id = id, TripId = trip.Id, RequestStopId = id, Status = status,
            CompletedAt = done, StopType = type, SkippedNoCargo = skipped };
        db.TripStops.Add(stop); return stop;
    }

    [Fact]
    public async Task CompletedValueCountsCurrentRootOnceAndUsesLastReconciliationAcrossRedeliveries()
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var root = SeedTrip(db, 1, Now.AddDays(-3), TripStatus.Completed);
        root.CompletedAt = Now.AddDays(-1); ContractFor(db, root, 1, 200000);
        db.Contracts.Add(new Contract { Id = 2, RequestId = root.RequestId, TotalAmount = 999999,
            Status = ContractStatus.Superseded, AcceptedAt = Now.AddDays(-3), CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}") });
        var supplement = SeedTrip(db, 2, Now.AddDays(-1), TripStatus.Completed); supplement.CompletedAt = Now.AddMinutes(-1);
        var child = db.TransportRequests.Local.Single(r => r.Id == supplement.RequestId);
        child.ParentRequestId = root.RequestId; child.RequestType = TransportRequestType.Redelivery;
        var yesterday = SeedTrip(db, 3, Now.AddDays(-5), TripStatus.Completed); yesterday.CompletedAt = Now.AddDays(-1);
        ContractFor(db, yesterday, 3, 100000);
        var old = SeedTrip(db, 4, Now.AddDays(-20), TripStatus.Completed); old.CompletedAt = Now.AddDays(-8);
        ContractFor(db, old, 4, 888888);
        var evidence = new Evidence { Items = { [root.RequestId] = Fulfilled(root.RequestId, 1, 1, 2, 2),
            [yesterday.RequestId] = Fulfilled(yesterday.RequestId, 3, 3), [old.RequestId] = Fulfilled(old.RequestId, 4, 4) } };
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();

        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now, Today, [], default);

        Assert.Equal(200000m, result.CompletedValueToday); Assert.Equal(0, result.FinanceExcluded);
        Assert.Equal(7, result.DailyValues.Count); Assert.Equal(Today.AddDays(-6), result.DailyValues[0].Date);
        Assert.Equal(100000m, result.DailyValues[^2].Amount); Assert.Equal(300000m, result.DailyValues.Sum(v => v.Amount));
        Assert.Empty(db.ChangeTracker.Entries()); Assert.Empty(db.AuditLogs);
    }

    [Theory]
    [InlineData("missing-evidence")]
    [InlineData("pending-reconciliation")]
    [InlineData("missing-date")]
    [InlineData("future-date")]
    [InlineData("wrong-contract")]
    [InlineData("inactive-contract")]
    public async Task IncompleteEvidenceDoesNotBecomeAFalseZeroOrCompletedRevenue(string missing)
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed); trip.CompletedAt = Now;
        ContractFor(db, trip, 1, 500000);
        var progress = Fulfilled(trip.RequestId, 1, 1);
        if (missing == "pending-reconciliation") progress = progress with { RootExpectedStatus = "IN_PROGRESS" };
        if (missing == "missing-date") trip.CompletedAt = null;
        if (missing == "future-date") trip.CompletedAt = Now.AddHours(1);
        if (missing == "wrong-contract") progress = progress with { CurrentContractId = 999 };
        if (missing == "inactive-contract") db.Contracts.Local.Single().Status = ContractStatus.Rejected;
        var evidence = new Evidence(); if (missing != "missing-evidence") evidence.Items[trip.RequestId] = progress;
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now, Today, [], default);
        Assert.Null(result.CompletedValueToday); Assert.Equal(1, result.FinanceExcluded);
        Assert.All(result.DailyValues, d => Assert.Equal(0, d.Amount));
    }

    [Fact]
    public async Task WithoutPostgresEvidenceCompletedStatusAloneCannotProveCompletion()
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed); trip.CompletedAt = Now; ContractFor(db, trip, 1, 500000);
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db).ReadAsync(Now, Today, [], default);
        Assert.Null(result.CompletedValueToday); Assert.Equal(1, result.FinanceExcluded);
    }

    [Fact]
    public async Task OnTimeUsesVietnamDayAndDoesNotTreatPartialFailedOrSkippedAsSuccessful()
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed);
        Stop(db, trip, 1, TripStopStatus.Completed, Now, Now); // boundary equality is on time
        Stop(db, trip, 2, TripStopStatus.Completed, Now, Now.AddTicks(-1));
        Stop(db, trip, 3, TripStopStatus.Partial, Now, Now.AddHours(1));
        Stop(db, trip, 4, TripStopStatus.Failed, Now, Now.AddHours(1));
        Stop(db, trip, 5, TripStopStatus.Completed, Now, null);
        Stop(db, trip, 6, TripStopStatus.Completed, null, Now);
        Stop(db, trip, 7, TripStopStatus.Completed, Now.AddDays(-1), Now);
        Stop(db, trip, 8, TripStopStatus.Completed, Now, Now, true);
        Stop(db, trip, 9, TripStopStatus.Completed, Now, Now, false, StopType.Pickup);
        Stop(db, trip, 10, TripStopStatus.Completed, Now.AddHours(1), Now.AddHours(2));
        var deleted = SeedTrip(db, 2, Now);
        db.TransportRequests.Local.Single(r => r.Id == deleted.RequestId).DeletedAt = Now;
        Stop(db, deleted, 11, TripStopStatus.Completed, Now, Now);
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db).ReadAsync(Now, Today, [], default);
        Assert.Equal(1, result.OnTimeDeliveries); Assert.Equal(4, result.EvaluatedDeliveries); Assert.Equal(3, result.ExcludedDeliveries);
    }

    [Fact]
    public async Task GpsUsesCurrentDriverAndWorkStartWithDeterministicOrderAndAlertsAreNotPreviewLimited()
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.Drivers.Add(new Driver { Id = 10, AccountId = 2, FullName = "Driver fixture" });
        for (var id = 1; id <= 4; id++)
        {
            var trip = SeedTrip(db, id, Now.AddDays(-1), TripStatus.InProgress);
            trip.ActualStartAt = Now.AddHours(-1); trip.CurrentDriverId = 10;
            if (id == 4) trip.WorkCompletedAt = Now;
            Stop(db, trip, id, TripStopStatus.Pending, null, Now.AddSeconds(-1));
        }
        SeedTrip(db, 5, Now.AddDays(1)); // future waiting trip is not today's alert
        SeedTrip(db, 6, Now);
        SeedTrip(db, 7, Now.AddDays(-1));
        void Gps(long id, long tripId, long driver, DateTimeOffset at, decimal latitude = 10, GpsSource source = GpsSource.Real) =>
            db.GpsLocations.Add(new GpsLocation { Id = id, TripId = tripId, DriverId = driver, RecordedAt = at,
                Latitude = latitude, Longitude = 106, Source = source });
        Gps(1, 1, 10, Now.AddMinutes(-5));
        Gps(2, 1, 10, Now.AddSeconds(-1), source: GpsSource.Simulated);
        Gps(3, 1, 10, Now.AddSeconds(-1), source: GpsSource.Real);
        Gps(4, 1, 99, Now); // former driver
        Gps(5, 1, 10, Now.AddHours(-2)); // before work
        Gps(6, 1, 10, Now.AddSeconds(1)); // future
        Gps(7, 1, 10, Now, latitude: 91); // invalid
        Gps(8, 2, 10, Now.AddSeconds(-91), source: GpsSource.Simulated);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var result = await new DashboardInsightsReader(db).ReadAsync(Now, Today, [1, 2], default);
        Assert.Equal(2, result.LiveTrips.Count);
        Assert.Equal(3, result.LiveTrips[0].Position!.LocationId); Assert.False(result.LiveTrips[0].Position!.IsSimulated);
        Assert.True(result.LiveTrips[1].Position!.IsSimulated);
        Assert.Equal(2, result.Alerts.Single(a => a.Kind == "WaitingAssignment").Count);
        Assert.Equal(3, result.Alerts.Single(a => a.Kind == "OverdueDelivery").Count);
        Assert.Equal(2, result.Alerts.Single(a => a.Kind == "StaleGps").TripId);
        Assert.Equal(3, result.Alerts.Single(a => a.Kind == "MissingGps").TripId);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task EmptyInsightsHaveZeroValuesSevenDaysAndNoSampleAlertsOrPositions()
    {
        using var factory = Factory(); using var scope = factory.Services.CreateScope();
        var result = await new DashboardInsightsReader(scope.ServiceProvider.GetRequiredService<LogisticsDbContext>())
            .ReadAsync(Now, Today, [], default);
        Assert.Equal(0m, result.CompletedValueToday); Assert.Equal(7, result.DailyValues.Count);
        Assert.Empty(result.Alerts); Assert.Empty(result.LiveTrips); Assert.Equal(0, result.EvaluatedDeliveries);
    }
}
