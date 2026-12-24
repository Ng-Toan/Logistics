using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static Logistics.IntegrationTests.Dashboard.DashboardReadServiceTests;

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
        await using var db = InMemoryDbFactory.Create();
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
        await using var db = InMemoryDbFactory.Create();
        db.Accounts.AddRange(
            new Account { Id = 1, Username = "admin", Role = AccountRole.Admin },
            new Account { Id = 2, Username = "active-driver", Role = AccountRole.Driver },
            new Account { Id = 10, Username = "on-leave", Role = AccountRole.Driver },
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
        await using var db = InMemoryDbFactory.Create();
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
        await using var db = InMemoryDbFactory.Create();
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
        await using var db = InMemoryDbFactory.Create();
        var result = await new DashboardReadService(db, new Clock()).ReadAsync();
        Assert.Equal(0, result.TripsToday);
        Assert.Equal(0, result.WorkingDrivers);
        Assert.Equal(0, result.ActiveDrivers);
        Assert.Equal(0, result.OperatingTrips);
        Assert.Empty(result.Trips);
    }
}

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
        await using var db = InMemoryDbFactory.Create();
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
    [InlineData(true, 285000)]
    [InlineData(false, null)]
    public async Task CompletedValueUsesFrozenFrameworkAmountOnlyWithMatchingFulfillment(bool matchingAgreement, int? expected)
    {
        await using var db = InMemoryDbFactory.Create();
        var standard = SeedTrip(db, 1, Now.AddHours(-2), TripStatus.Completed);
        standard.CompletedAt = Now.AddMinutes(-30);
        ContractFor(db, standard, 1, 200000);
        var regular = SeedTrip(db, 2, Now.AddHours(-1), TripStatus.Completed);
        regular.CompletedAt = Now.AddMinutes(-10);
        var root = db.TransportRequests.Local.Single(r => r.Id == regular.RequestId);
        root.Status = TransportRequestStatus.Closed;
        root.FrameworkAgreementId = 27;
        root.AgreedTotalAmount = 85000m;
        var evidence = new Evidence
        {
            Items =
            {
                [standard.RequestId] = Fulfilled(standard.RequestId, 1, standard.Id),
                [regular.RequestId] = Fulfilled(regular.RequestId, 0, regular.Id) with
                {
                    RootStatus = "CLOSED", RootExpectedStatus = "CLOSED",
                    CurrentContractId = null, CurrentContractActive = false,
                    FrameworkAgreementId = matchingAgreement ? 27 : 28,
                    FrameworkSettlementReady = true, AgreedTotalAmount = 85000m
                }
            }
        };
        await db.SaveChangesAsync();

        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now, Today, [], default);

        Assert.Equal((decimal?)expected, result.CompletedValueToday);
        Assert.Equal(matchingAgreement ? 285000m : 200000m, result.DailyValues[^1].Amount);
        if (matchingAgreement)
            Assert.Empty(result.FinanceExclusions);
        else
            Assert.Equal("FrameworkAgreementNeedsReview", Assert.Single(result.FinanceExclusions).Reason);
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
        await using var db = InMemoryDbFactory.Create();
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
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(result.FinanceExclusions).Reason));
        Assert.All(result.DailyValues, d => Assert.Equal(0, d.Amount));
    }

    [Fact]
    public async Task WithoutPostgresEvidenceCompletedStatusAloneCannotProveCompletion()
    {
        await using var db = InMemoryDbFactory.Create();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed); trip.CompletedAt = Now; ContractFor(db, trip, 1, 500000);
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db).ReadAsync(Now, Today, [], default);
        Assert.Null(result.CompletedValueToday); Assert.Equal(1, result.FinanceExcluded);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task RootDeadlineIsEvaluatedOnceRegardlessOfLegacyWindows(bool legacy)
    {
        await using var db = InMemoryDbFactory.Create();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed); trip.WorkCompletedAt = Now; trip.CompletedAt = Now.AddMinutes(20);
        var root = db.TransportRequests.Local.Single(r => r.Id == trip.RequestId);
        root.Status = TransportRequestStatus.Completed; root.RequestedDeliveryAt = Now;
        Stop(db, trip, 1, TripStopStatus.Completed, Now.AddMinutes(-1), legacy ? Now.AddDays(-2) : null);
        Stop(db, trip, 2, TripStopStatus.Completed, Now, legacy ? Now.AddDays(-2) : null);
        var evidence = new Evidence { Items = { [root.Id] = Fulfilled(root.Id, 1, trip.Id) } };
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now.AddHours(1), Today, [], default);
        Assert.Equal(100m, result.CustomerOnTimePercentage);
        Assert.Equal(1, result.OnTimeDeliveries); Assert.Equal(1, result.EvaluatedDeliveries); Assert.Equal(0, result.ExcludedDeliveries);
        Assert.DoesNotContain(result.Alerts, a => a.Kind == "OverdueDelivery");
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task MultipleStopsShareOneCustomerDeadlineAndOneUnconfirmedAlert(bool legacy)
    {
        await using var db = InMemoryDbFactory.Create();
        var trip = SeedTrip(db, 1, Now.AddHours(-1), TripStatus.InProgress); trip.ActualStartAt = Now.AddHours(-1);
        db.TransportRequests.Local.Single().RequestedDeliveryAt = Now.AddMinutes(-1);
        Stop(db, trip, 1, TripStopStatus.Pending, null, legacy ? Now.AddDays(1) : null);
        Stop(db, trip, 2, TripStopStatus.Pending, null, legacy ? Now.AddDays(-1) : null);
        await db.SaveChangesAsync();
        var dashboard = await new DashboardInsightsReader(db).ReadAsync(Now, Today, [], default);
        var alerts = await new Logistics.Infrastructure.Notifications.OperationalAlertReader(db).ReadAsync(Now, Today, default);
        Assert.Equal(1, dashboard.Alerts.Single(a => a.Kind == "OverdueDelivery").Count);
        var alert = Assert.Single(alerts.Items, a => a.Kind == "OverdueDelivery");
        Assert.Contains("chưa đủ căn cứ", alert.Message);
        Assert.Null(dashboard.CustomerOnTimePercentage); Assert.Equal(0, dashboard.EvaluatedDeliveries);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task MissingDesiredTimeOrActualDeliveryIsUnknown(bool missingDesired)
    {
        await using var db = InMemoryDbFactory.Create();
        var trip = SeedTrip(db, 1, Now, TripStatus.Completed); trip.ActualStartAt = Now.AddHours(-1); trip.CompletedAt = Now;
        var root = db.TransportRequests.Local.Single(); root.Status = TransportRequestStatus.Completed;
        root.RequestedDeliveryAt = missingDesired ? null : Now;
        if (missingDesired) Stop(db, trip, 1, TripStopStatus.Completed, Now, Now.AddDays(-1));
        var evidence = new Evidence { Items = { [root.Id] = Fulfilled(root.Id, 1, 1) } };
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now, Today, [], default);
        Assert.Null(result.CustomerOnTimePercentage);
        Assert.Equal(0, result.EvaluatedDeliveries); Assert.Equal(0, result.OnTimeDeliveries); Assert.Equal(1, result.ExcludedDeliveries);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task FailedHistoryDoesNotRequireFakeCompletionWhenSharedFulfillmentConfirmsTheChain(bool fulfilled)
    {
        await using var db = InMemoryDbFactory.Create();
        var failed = SeedTrip(db, 1, Now.AddDays(-1), TripStatus.Paused);
        ContractFor(db, failed, 1, 250000);
        var delivery = SeedTrip(db, 2, Now, TripStatus.Completed); delivery.WorkCompletedAt = Now; delivery.CompletedAt = Now.AddMinutes(10);
        var child = db.TransportRequests.Local.Single(r => r.Id == delivery.RequestId);
        child.ParentRequestId = failed.RequestId; child.RequestType = TransportRequestType.Redelivery;
        db.ReturnHandovers.Add(new() { Id = 1, TripId = failed.Id, HandedOverAt = Now.AddMinutes(-20), ConfirmedAt = Now.AddMinutes(-10), Status = ReturnHandoverStatus.Confirmed });
        Stop(db, delivery, 1, TripStopStatus.Completed, Now, null);
        var progress = Fulfilled(failed.RequestId, 1, 1, 2);
        progress = progress with { RootObligationsComplete = fulfilled, RootTripsCompleted = fulfilled,
            Executions = [progress.Executions[0] with { TripStatus = "FAILED" }, progress.Executions[1]] };
        var evidence = new Evidence { Items = { [failed.RequestId] = progress } };
        await db.SaveChangesAsync();
        var result = await new DashboardInsightsReader(db, evidence).ReadAsync(Now, Today, [], default);
        Assert.Equal(fulfilled ? 250000m : (decimal?)null, result.CompletedValueToday);
        Assert.Equal(fulfilled ? 0 : 1, result.FinanceExcluded);
        Assert.Null(failed.CompletedAt); Assert.Null(failed.WorkCompletedAt);
    }

    [Fact]
    public async Task GpsUsesCurrentDriverAndWorkStartWithDeterministicOrderAndAlertsAreNotPreviewLimited()
    {
        await using var db = InMemoryDbFactory.Create();
        db.Drivers.Add(new Driver { Id = 10, AccountId = 2, FullName = "Driver fixture" });
        for (var id = 1; id <= 4; id++)
        {
            var trip = SeedTrip(db, id, Now.AddDays(-1), TripStatus.InProgress);
            trip.ActualStartAt = Now.AddHours(-1); trip.CurrentDriverId = 10;
            if (id == 4) trip.WorkCompletedAt = Now;
            Stop(db, trip, id, TripStopStatus.Pending, null, null);
            db.TransportRequests.Local.Single(r => r.Id == trip.RequestId).RequestedDeliveryAt = Now.AddSeconds(-1);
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
        Assert.Equal(4, result.Alerts.Single(a => a.Kind == "OverdueDelivery").Count);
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
