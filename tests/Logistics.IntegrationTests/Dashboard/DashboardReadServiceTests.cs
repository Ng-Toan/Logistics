using Logistics.Contracts.Dashboard;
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
        RequestId = root,
        RootRequestId = root,
        RootStatus = "COMPLETED",
        RootExpectedStatus = "COMPLETED",
        CurrentContractId = contract,
        CurrentContractActive = true,
        RootStarted = true,
        RootObligationsComplete = true,
        RootTripsCompleted = true,
        Executions = trips.Select((id, i) => new FulfillmentExecution(
            root + i,
            $"REQ-{i}",
            "COMPLETED",
            i > 0,
            id,
            $"TRIP-{id}",
            "Completed",
            "Full",
            true,
            true)).ToArray()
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

    private sealed class CountingEvidence : IDashboardCompletionReader
    {
        public Dictionary<long, RequestFulfillment> Items { get; } = [];
        public int Calls { get; private set; }
        public List<int> BatchSizes { get; } = [];

        public Task<IReadOnlyDictionary<long, RequestFulfillment>> ReadAsync(long[] ids, CancellationToken ct)
        {
            Calls++;
            BatchSizes.Add(ids.Length);
            IReadOnlyDictionary<long, RequestFulfillment> result = Items
                .Where(p => ids.Contains(p.Key))
                .ToDictionary();
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task PreloadedEmptyTimingAvoidsDuplicateReadsAndDashboardReadsTimingOnce()
    {
        await using var db = InMemoryDbFactory.Create();
        var trip = SeedTrip(db, 1, Now.AddHours(-2), TripStatus.Completed);
        trip.WorkCompletedAt = Now.AddMinutes(-30);
        var root = db.TransportRequests.Local.Single();
        root.Status = TransportRequestStatus.Completed;
        root.RequestedDeliveryAt = Now;
        ContractFor(db, trip, 1, 150000m);
        Stop(db, trip, 1, TripStopStatus.Completed, Now.AddMinutes(-10), null);
        await db.SaveChangesAsync();

        var evidenceForAlert = new CountingEvidence();
        var alerts = await new Logistics.Infrastructure.Notifications.OperationalAlertReader(db, evidenceForAlert)
            .ReadAsync(Now, Today, default, preloadedTiming: []);
        Assert.Equal(0, evidenceForAlert.Calls);
        Assert.DoesNotContain(alerts.Items, a => a.Kind == "OverdueDelivery");

        var evidenceForDashboard = new CountingEvidence
        {
            Items = { [trip.RequestId] = Fulfilled(trip.RequestId, 1, trip.Id) }
        };
        var result = await new DashboardInsightsReader(db, evidenceForDashboard)
            .ReadAsync(Now, Today, [], default);
        // Exactly 2 calls: once in FinanceAsync, once in RequestDeliveryTimingReader (reused by OperationalAlertReader).
        Assert.Equal(2, evidenceForDashboard.Calls);
        Assert.Equal(150000m, result.CompletedValueToday);
        Assert.Equal(100m, result.CustomerOnTimePercentage);
    }

    [Fact]
    public async Task BatchedEvidenceHandlesOver100RootsDistinctDatesAndLookupByRequestId()
    {
        await using var db = InMemoryDbFactory.Create();
        var evidence = new CountingEvidence();

        for (var i = 1; i <= 105; i++)
        {
            var trip = SeedTrip(db, i, Now.AddDays(-10), TripStatus.Completed);
            var daysAgo = i % 7;
            trip.WorkCompletedAt = Now.AddDays(-daysAgo);
            ContractFor(db, trip, i, i * 1000m);
            evidence.Items[trip.RequestId] = Fulfilled(trip.RequestId, i, trip.Id);
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardInsightsReader(db, evidence)
            .ReadAsync(Now, Today, [], default);

        // 105 roots chunk into [100, 5] for FinanceAsync and [100, 5] for RequestDeliveryTimingReader = 4 calls total.
        Assert.Equal(4, evidence.Calls);
        Assert.Equal([100, 5, 100, 5], evidence.BatchSizes);
        Assert.Empty(result.FinanceExclusions);

        var expectedTotal = Enumerable.Range(1, 105).Sum(i => i * 1000m);
        var expectedToday = Enumerable.Range(1, 105).Where(i => i % 7 == 0).Sum(i => i * 1000m);
        Assert.Equal(expectedToday, result.CompletedValueToday);
        Assert.Equal(expectedTotal, result.DailyValues.Sum(v => v.Amount));
    }

    [Fact]
    public async Task FinanceAndTimingRespectWorkCompletedHandoverMidnightAndLaterClosedPayment()
    {
        await using var db = InMemoryDbFactory.Create();
        var vietnamMidnight = DateTimeOffset.Parse("2026-12-10T17:00:00Z"); // 2026-12-11 00:00 UTC+7
        var evidence = new CountingEvidence();

        // Root 1: WorkCompletedAt yesterday 23:50 UTC+7, CompletedAt today 00:10 UTC+7 -> Finance uses WorkCompletedAt (yesterday)
        var t1 = SeedTrip(db, 1, vietnamMidnight.AddHours(-5), TripStatus.Completed);
        t1.WorkCompletedAt = vietnamMidnight.AddMinutes(-10);
        t1.CompletedAt = vietnamMidnight.AddMinutes(10);
        ContractFor(db, t1, 1, 100000m);
        var r1 = db.TransportRequests.Local.Single(r => r.Id == t1.RequestId);
        r1.Status = TransportRequestStatus.Closed;
        r1.RequestedDeliveryAt = vietnamMidnight.AddMinutes(-5);
        Stop(db, t1, 1, TripStopStatus.Completed, vietnamMidnight.AddMinutes(-15), null);
        evidence.Items[r1.Id] = Fulfilled(r1.Id, 1, t1.Id) with { RootStatus = "CLOSED", RootExpectedStatus = "CLOSED" };

        // Root 2: WorkCompletedAt yesterday, delayed handover confirmation crosses midnight into today -> Finance moves to today
        var t2 = SeedTrip(db, 2, vietnamMidnight.AddHours(-5), TripStatus.Completed);
        t2.WorkCompletedAt = vietnamMidnight.AddMinutes(-30);
        ContractFor(db, t2, 2, 250000m);
        db.ReturnHandovers.Add(new ReturnHandover
        {
            Id = 1,
            TripId = t2.Id,
            HandedOverAt = vietnamMidnight.AddMinutes(-5),
            ConfirmedAt = vietnamMidnight.AddMinutes(5),
            Status = ReturnHandoverStatus.Confirmed
        });
        var r2 = db.TransportRequests.Local.Single(r => r.Id == t2.RequestId);
        r2.RequestedDeliveryAt = vietnamMidnight.AddMinutes(-20);
        Stop(db, t2, 2, TripStopStatus.Completed, vietnamMidnight.AddMinutes(-35), null);
        evidence.Items[r2.Id] = Fulfilled(r2.Id, 2, t2.Id);

        // Root 3: Expired framework agreement after assignment still counts when fulfillment is ready
        var t3 = SeedTrip(db, 3, Now.AddHours(-2), TripStatus.Completed);
        t3.WorkCompletedAt = Now.AddMinutes(-30);
        var r3 = db.TransportRequests.Local.Single(r => r.Id == t3.RequestId);
        r3.Status = TransportRequestStatus.Closed;
        r3.FrameworkAgreementId = 55;
        r3.AgreedTotalAmount = 90000m;
        db.CustomerFrameworkAgreements.Add(new CustomerFrameworkAgreement
        {
            Id = 55,
            CustomerId = 100,
            AgreementNumber = "FA-EXPIRED",
            Status = FrameworkAgreementStatus.Expired,
            EffectiveFrom = Now.AddDays(-60),
            EffectiveTo = Now.AddDays(-1)
        });
        evidence.Items[r3.Id] = Fulfilled(r3.Id, 0, t3.Id) with
        {
            RootStatus = "CLOSED",
            RootExpectedStatus = "CLOSED",
            CurrentContractId = null,
            CurrentContractActive = false,
            FrameworkAgreementId = 55,
            FrameworkSettlementReady = true,
            AgreedTotalAmount = 90000m
        };

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardInsightsReader(db, evidence)
            .ReadAsync(Now, Today, [], default);

        Assert.Empty(result.FinanceExclusions);
        // Yesterday: r1 (100k); Today: r2 (250k) + r3 (90k) = 340k
        Assert.Equal(100000m, result.DailyValues[^2].Amount);
        Assert.Equal(340000m, result.DailyValues[^1].Amount);
        Assert.Equal(340000m, result.CompletedValueToday);
        // Customer on-time uses CustomerFinishedAt (stops): r1 & r2 finished before requested time (2/2 today? r1 & r2 finished yesterday so 0 today, none overdue).
        Assert.DoesNotContain(result.Alerts, a => a.Kind == "OverdueDelivery");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(30)]
    public async Task TrendPeriodsReturnExactZeroFilledBucketsAndKeepFinanceIndependent(int days)
    {
        await using var db = InMemoryDbFactory.Create();
        var vietnamMidnight = DateTimeOffset.Parse("2026-12-10T17:00:00Z"); // 2026-12-11 00:00 UTC+7

        // Today trip with completed work + excluded historical completed request (missing evidence)
        var tToday = SeedTrip(db, 1, vietnamMidnight, TripStatus.Completed);
        tToday.WorkCompletedAt = Now.AddMinutes(-30);
        ContractFor(db, tToday, 1, 200000m);

        var tExcluded = SeedTrip(db, 2, vietnamMidnight.AddDays(-20), TripStatus.Completed);
        tExcluded.WorkCompletedAt = vietnamMidnight.AddDays(-20);
        ContractFor(db, tExcluded, 2, 50000m); // No evidence entry -> excluded for ALL trend windows!

        var evidence = new CountingEvidence
        {
            Items = { [tToday.RequestId] = Fulfilled(tToday.RequestId, 1, tToday.Id) }
        };

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new DashboardReadService(
            db,
            new Clock(),
            new DashboardInsightsReader(db, evidence));

        var result = await service.ReadAsync(days);
        var insight = Assert.IsType<DashboardInsightsResponse>(result.Insights);

        Assert.Equal(days, insight.TrendDays);
        Assert.Equal(days, insight.DailyValues.Count);
        Assert.Equal(days, insight.DailyTripCounts.Count);
        Assert.Equal(Today.AddDays(-(days - 1)), insight.DailyValues[0].Date);
        Assert.Equal(Today, insight.DailyValues[^1].Date);
        Assert.Equal(Today.AddDays(-(days - 1)), insight.DailyTripCounts[0].Date);
        Assert.Equal(Today, insight.DailyTripCounts[^1].Date);

        // Excluded historical record stays excluded regardless of 7 vs 14 vs 30 day window.
        Assert.Null(insight.CompletedValueToday);
        Assert.Equal(1, insight.FinanceExcluded);
        Assert.Equal(200000m, insight.DailyValues[^1].Amount);
        Assert.Equal(result.TripsToday, insight.TodayTripStatuses.Sum(s => s.Count));
        Assert.Equal(result.TripsToday, insight.DailyTripCounts[^1].TripCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    [InlineData(10)]
    [InlineData(90)]
    public async Task InvalidTrendPeriodThrowsBadRequest(int days)
    {
        await using var db = InMemoryDbFactory.Create();
        var service = new DashboardReadService(db, new Clock());
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.BadRequestException>(
            () => service.ReadAsync(days));
    }

    [Fact]
    public async Task TodayTripStatusesCoverAllEightStatusesRespectBoundariesAndMatchTripsToday()
    {
        await using var db = InMemoryDbFactory.Create();
        var start = DateTimeOffset.Parse("2026-12-10T17:00:00Z"); // 2026-12-11 00:00 UTC+7
        var allStatuses = new[]
        {
            TripStatus.WaitingAssignment,
            TripStatus.Assigned,
            TripStatus.InProgress,
            TripStatus.Paused,
            TripStatus.AwaitingReconciliation,
            TripStatus.Completed,
            TripStatus.Failed,
            TripStatus.Cancelled
        };

        for (var i = 0; i < allStatuses.Length; i++)
        {
            SeedTrip(db, i + 1, start.AddHours(i), allStatuses[i]);
        }

        // ExecutionStartAt moves a yesterday-planned trip into today.
        SeedTrip(db, 20, start.AddDays(-2), TripStatus.Assigned).ExecutionStartAt = start.AddMinutes(5);
        // Right before midnight (yesterday) & exact end midnight (tomorrow) -> excluded from today.
        SeedTrip(db, 21, start.AddTicks(-1), TripStatus.Completed);
        SeedTrip(db, 22, start.AddDays(1), TripStatus.WaitingAssignment);
        // Deleted request -> excluded completely.
        var deleted = SeedTrip(db, 23, start.AddHours(1), TripStatus.InProgress);
        db.TransportRequests.Local.Single(r => r.Id == deleted.RequestId).DeletedAt = Now;

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardReadService(db, new Clock()).ReadAsync(7);
        var insight = Assert.IsType<DashboardInsightsResponse>(result.Insights);

        Assert.Equal(9, result.TripsToday);
        Assert.Equal(8, insight.TodayTripStatuses.Count);
        Assert.Equal(result.TripsToday, insight.TodayTripStatuses.Sum(s => s.Count));
        Assert.Equal(result.TripsToday, insight.DailyTripCounts[^1].TripCount);
        Assert.Equal(2, insight.TodayTripStatuses.Single(s => s.Status == nameof(TripStatus.Assigned)).Count);
        Assert.Equal(1, insight.TodayTripStatuses.Single(s => s.Status == nameof(TripStatus.Failed)).Count);
        Assert.Equal(1, insight.TodayTripStatuses.Single(s => s.Status == nameof(TripStatus.Cancelled)).Count);
        // Yesterday has trip 21; trip 20 moved to today; trip 23 deleted.
        Assert.Equal(1, insight.DailyTripCounts[^2].TripCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingWorkEnforcesActionablePrerequisitesCurrentContractResolutionAndWorkflowFlag(bool enabled)
    {
        await using var db = InMemoryDbFactory.Create();
        db.Customers.Add(new Customer { Id = 100, CustomerName = "Khách kiểm thử" });

        var reqPending = new TransportRequest { Id = 1, CustomerId = 100, RequestCode = "REQ-P", Status = TransportRequestStatus.PendingReview };
        var reqPendingDeleted = new TransportRequest { Id = 2, CustomerId = 100, RequestCode = "REQ-PD", Status = TransportRequestStatus.PendingReview, DeletedAt = Now };
        var reqApproved1 = new TransportRequest { Id = 3, CustomerId = 100, RequestCode = "REQ-A1", Status = TransportRequestStatus.Approved };
        var reqApproved2 = new TransportRequest { Id = 4, CustomerId = 100, RequestCode = "REQ-A2", Status = TransportRequestStatus.Approved };
        var reqInProgress = new TransportRequest { Id = 5, CustomerId = 100, RequestCode = "REQ-IP", Status = TransportRequestStatus.InProgress };
        var reqDeletedApproved = new TransportRequest { Id = 6, CustomerId = 100, RequestCode = "REQ-DA", Status = TransportRequestStatus.Approved, DeletedAt = Now };
        db.TransportRequests.AddRange(reqPending, reqPendingDeleted, reqApproved1, reqApproved2, reqInProgress, reqDeletedApproved);

        // Actionable quote on Approved reqApproved1 vs non-actionable on InProgress / deleted / Sent
        db.Quotations.AddRange(
            new Quotation { Id = 1, RequestId = 3, QuotationNumber = "Q-OK", Status = QuotationStatus.Draft, InternalReviewStatus = InternalReviewStatus.PendingReview },
            new Quotation { Id = 2, RequestId = 5, QuotationNumber = "Q-IP", Status = QuotationStatus.Draft, InternalReviewStatus = InternalReviewStatus.PendingReview },
            new Quotation { Id = 3, RequestId = 6, QuotationNumber = "Q-DEL", Status = QuotationStatus.Draft, InternalReviewStatus = InternalReviewStatus.PendingReview },
            new Quotation { Id = 4, RequestId = 3, QuotationNumber = "Q-SENT", Status = QuotationStatus.Sent, InternalReviewStatus = InternalReviewStatus.PendingReview });

        // Actionable contract: reqApproved1 has valid resolved pointer -> contract 10
        db.Contracts.Add(new Contract
        {
            Id = 10, RequestId = 3, ContractNumber = "C-OK", Status = ContractStatus.Draft,
            InternalReviewStatus = InternalReviewStatus.PendingReview,
            CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}")
        });
        db.CurrentContractRecords.Add(new CurrentContract { RequestId = 3, ContractId = 10 });

        // Non-actionable contract: reqApproved2 has Draft PendingReview contract 11, but another Active contract 12 makes resolution NeedsReview!
        db.Contracts.AddRange(
            new Contract
            {
                Id = 11, RequestId = 4, ContractNumber = "C-BAD-PTR", Status = ContractStatus.Draft,
                InternalReviewStatus = InternalReviewStatus.PendingReview,
                CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}")
            },
            new Contract
            {
                Id = 12, RequestId = 4, ContractNumber = "C-OTHER-ACTIVE", Status = ContractStatus.Active,
                AcceptedAt = Now.AddDays(-1),
                CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}")
            });
        db.CurrentContractRecords.Add(new CurrentContract { RequestId = 4, ContractId = 11 });

        // Non-actionable contract on non-Approved request
        db.Contracts.Add(new Contract
        {
            Id = 13, RequestId = 5, ContractNumber = "C-IP", Status = ContractStatus.Draft,
            InternalReviewStatus = InternalReviewStatus.PendingReview,
            CustomerSnapshot = System.Text.Json.JsonDocument.Parse("{}")
        });
        db.CurrentContractRecords.Add(new CurrentContract { RequestId = 5, ContractId = 13 });

        // Trips: reconciliation trip (even with WorkCompletedAt != null) counts; deleted request trip excluded.
        var tripRecon = new Trip { Id = 1, RequestId = 5, TripCode = "T-RECON", Status = TripStatus.AwaitingReconciliation, WorkCompletedAt = Now, PlannedStartAt = Now };
        var tripDeleted = new Trip { Id = 2, RequestId = 6, TripCode = "T-DEL", Status = TripStatus.AwaitingReconciliation, PlannedStartAt = Now };
        db.Trips.AddRange(tripRecon, tripDeleted);

        // Multiple incidents on one trip; resolved CANNOT_CONTINUE excluded; deleted request incident excluded.
        db.Incidents.AddRange(
            new Incident { Id = 1, TripId = 1, Status = IncidentStatus.Open, ContinuationStatus = "CANNOT_CONTINUE", Description = "A" },
            new Incident { Id = 2, TripId = 1, Status = IncidentStatus.InProgress, ContinuationStatus = "CANNOT_CONTINUE", Description = "B" },
            new Incident { Id = 3, TripId = 1, Status = IncidentStatus.Open, ContinuationStatus = "CAN_CONTINUE", Description = "C" },
            new Incident { Id = 4, TripId = 1, Status = IncidentStatus.Resolved, ContinuationStatus = "CANNOT_CONTINUE", Description = "D" },
            new Incident { Id = 5, TripId = 2, Status = IncidentStatus.Open, ContinuationStatus = "CANNOT_CONTINUE", Description = "DEL" });

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var options = Microsoft.Extensions.Options.Options.Create(
            new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = enabled });

        var result = await new DashboardInsightsReader(db, staffWorkflow: options)
            .ReadAsync(Now, Today, [], default, 7);

        var pending = Assert.IsType<DashboardPendingWorkSummary>(result.PendingWork);
        Assert.Equal(enabled, pending.InternalReviewEnabled);
        Assert.Equal(1, pending.PendingReviewRequests);
        Assert.Equal(enabled ? 1 : null, pending.PendingReviewQuotations);
        Assert.Equal(enabled ? 1 : null, pending.PendingReviewContracts);
        Assert.Equal(3, pending.OpenIncidents);
        Assert.Equal(2, pending.CannotContinueIncidents);
        Assert.Equal(1, pending.AwaitingReconciliationTrips);
    }

    [Theory]
    [InlineData("prior-day-known")]
    [InlineData("today-known")]
    [InlineData("prior-day-root-mismatch")]
    public async Task PriorDayExcludedRootDoesNotNullCompletedValueTodayWhileTodayOrUnknownExclusionStillDoes(string scenario)
    {
        await using var db = InMemoryDbFactory.Create();
        var vietnamMidnight = DateTimeOffset.Parse("2026-12-10T17:00:00Z"); // 2026-12-11 00:00 UTC+7

        var todayTrip = SeedTrip(db, 1, vietnamMidnight, TripStatus.Completed);
        todayTrip.WorkCompletedAt = Now.AddMinutes(-30);
        ContractFor(db, todayTrip, 1, 200000m);

        var excludedTrip = SeedTrip(
            db,
            2,
            scenario == "today-known" ? vietnamMidnight.AddHours(1) : vietnamMidnight.AddDays(-2),
            TripStatus.Completed);
        excludedTrip.WorkCompletedAt = scenario == "today-known"
            ? Now.AddMinutes(-15)
            : vietnamMidnight.AddHours(-2);
        // Intentionally omit active contract so excludedTrip is excluded for MissingCurrentActiveContract.
        db.TransportRequests.Local.Single(r => r.Id == excludedTrip.RequestId).Status = TransportRequestStatus.Completed;

        var excludedProgress = Fulfilled(excludedTrip.RequestId, 99, excludedTrip.Id);
        if (scenario == "prior-day-root-mismatch")
        {
            excludedProgress = excludedProgress with { RootRequestId = excludedTrip.RequestId + 999 };
        }

        var evidence = new Evidence
        {
            Items =
            {
                [todayTrip.RequestId] = Fulfilled(todayTrip.RequestId, 1, todayTrip.Id),
                [excludedTrip.RequestId] = excludedProgress
            }
        };

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await new DashboardInsightsReader(db, evidence)
            .ReadAsync(Now, Today, [], default);

        Assert.Equal(1, result.FinanceExcluded);
        Assert.Equal(excludedTrip.RequestId, Assert.Single(result.FinanceExclusions).RootRequestId);
        Assert.Equal(200000m, result.DailyValues[^1].Amount);
        Assert.Equal(scenario == "prior-day-known" ? 200000m : (decimal?)null, result.CompletedValueToday);
    }
}
