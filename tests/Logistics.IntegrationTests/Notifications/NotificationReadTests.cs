using System.Net;
using System.Net.Http.Json;
using Logistics.Contracts.Notifications;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using static Logistics.IntegrationTests.Dashboard.DashboardReadServiceTests;

namespace Logistics.IntegrationTests.Notifications;

public sealed class NotificationReadTests
{
    private static GeoApiTests.GeoFactory NewFactory() => new(configureExtra: services =>
    {
        services.RemoveAll<IHostedService>();
        // Keep the authentication clock real; fix only the feed's business evaluation time.
        services.AddScoped<Logistics.Application.Notifications.INotificationReadService>(sp => new NotificationReadService(
            sp.GetRequiredService<LogisticsDbContext>(), new Clock(), sp.GetRequiredService<OperationalAlertReader>()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
    });
    private static NotificationReadService Reader(LogisticsDbContext db) => new(db, new Clock(), new(db));
    private static void Assignment(LogisticsDbContext db, long id, long trip, DateTimeOffset at, bool current = true) =>
        db.TripAssignments.Add(new() { Id = id, TripId = trip, DriverId = 10, AssignedAt = at, IsCurrent = current });
    private static void Driver(LogisticsDbContext db) => db.Drivers.Add(new() { Id = 10, AccountId = 2, FullName = "Driver Tess" });

    [Fact]
    public async Task AssignmentHistoryIsReadOnlyAndDoesNotClaimDriverAcknowledgedIt()
    {
        using var factory = NewFactory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); Driver(db);
        SeedTrip(db, 1, Now, TripStatus.Assigned); SeedTrip(db, 2, Now, TripStatus.Completed);
        var deleted = SeedTrip(db, 3, Now, TripStatus.Assigned);
        db.TransportRequests.Local.Single(r => r.Id == deleted.RequestId).DeletedAt = Now;
        Assignment(db, 1, 1, Now); Assignment(db, 2, 2, Now.AddDays(-3), false);
        Assignment(db, 3, 3, Now); Assignment(db, 4, 1, Now.AddMinutes(1)); Assignment(db, 5, 1, default);
        db.Notifications.Add(new() { Id = 1, AccountId = 1, Title = "Existing inbox", Message = "Must remain untouched", CreatedAt = Now, IsRead = false });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();

        var response = await Reader(db).ReadAsync(new() { Kind = "assignment", Search = " DRIVER TESS " });

        Assert.Equal(NotificationKinds.Assignment, response.Kind); Assert.Equal("DRIVER TESS", response.Search);
        Assert.Equal(2, response.Total); Assert.Equal(new long[] { 1, 2 }, response.Items.Select(n => n.TripId));
        Assert.All(response.Items, n => { Assert.Equal("Đã phân công tài xế", n.Title); Assert.DoesNotContain("xác nhận", n.Message); });
        Assert.Empty(db.ChangeTracker.Entries()); Assert.Empty(db.AuditLogs);
        Assert.False(db.Notifications.Single().IsRead); Assert.Equal(5, db.TripAssignments.Count());
    }

    [Fact]
    public async Task PaginationMergesAssignmentsAndCurrentAlertsWithoutDuplicatesOrMissingRowsAtTies()
    {
        using var factory = NewFactory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); Driver(db);
        SeedTrip(db, 1, Now, TripStatus.Assigned);
        for (var id = 1; id <= 35; id++) Assignment(db, id, 1, Now.AddMinutes(-(id / 4)), false);
        for (var id = 2; id <= 9; id++) SeedTrip(db, id, Now.AddMinutes(-(id / 2)));
        await db.SaveChangesAsync();
        var reader = Reader(db);
        var all = await reader.ReadAsync(new() { PageSize = 50 }); Assert.Equal(43, all.Total);
        var paged = new List<NotificationFeedItem>();
        for (var page = 1; page <= 15; page++) paged.AddRange((await reader.ReadAsync(new() { PageSize = 3, Page = page })).Items);
        Assert.Equal(all.Items.Select(n => n.Id), paged.Select(n => n.Id));
        Assert.Equal(43, paged.Select(n => n.Id).Distinct().Count());
        var filtered = await reader.ReadAsync(new() { Kind = NotificationKinds.WaitingAssignment, Search = "trip-2" });
        Assert.Equal(1, filtered.Total); Assert.Equal(2, Assert.Single(filtered.Items).TripId);
        var clamped = await reader.ReadAsync(new() { PageSize = 3, Page = 10000 });
        Assert.Equal(15, clamped.Page); Assert.Single(clamped.Items);
        Assert.Empty((await reader.ReadAsync(new() { Search = "%'&" })).Items);
    }

    [Fact]
    public async Task NotificationAlertCountsAgreeWithDashboardAndDisappearWhenUnderlyingStateChanges()
    {
        using var factory = NewFactory(); using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); Driver(db);
        var working = SeedTrip(db, 1, Now.AddDays(-1), TripStatus.InProgress);
        working.ActualStartAt = Now.AddHours(-1); working.CurrentDriverId = 10;
        db.TransportRequests.Local.Single(r => r.Id == working.RequestId).RequestedDeliveryAt = Now.AddMinutes(-10);
        var missing = SeedTrip(db, 2, Now, TripStatus.Paused); missing.ActualStartAt = Now.AddMinutes(-10); missing.CurrentDriverId = 10;
        SeedTrip(db, 3, Now);
        SeedTrip(db, 4, Now.AddDays(1)); // future waiting trip excluded
        db.RequestStops.Add(new() { Id = 1, RequestId = working.RequestId, StopType = StopType.Delivery, WindowEndAt = Now.AddMinutes(-10) });
        db.TripStops.Add(new() { Id = 1, TripId = 1, RequestStopId = 1, StopType = StopType.Delivery, PlannedSequence = 2 });
        db.GpsLocations.Add(new() { Id = 1, TripId = 1, DriverId = 10, RecordedAt = Now.AddSeconds(-91), Latitude = 10, Longitude = 106, Source = GpsSource.Simulated });
        db.GpsLocations.Add(new() { Id = 2, TripId = 1, DriverId = 99, RecordedAt = Now, Latitude = 11, Longitude = 107 });
        await db.SaveChangesAsync();
        var feed = await Reader(db).ReadAsync(new());
        var dashboard = await new DashboardReadService(db, new Clock()).ReadAsync();
        Assert.Equal(4, feed.Total);
        foreach (var group in dashboard.Insights!.Alerts)
            Assert.Equal(group.Count, feed.Items.Count(n => n.Kind == group.Kind));
        var stale = Assert.Single(feed.Items, n => n.Kind == NotificationKinds.StaleGps);
        Assert.True(stale.IsSimulated); Assert.Equal(Now.AddSeconds(-91), stale.BasisAt);
        Assert.Equal(2, feed.Items.Single(n => n.Kind == NotificationKinds.MissingGps).TripId);

        db.GpsLocations.Add(new() { Id = 3, TripId = 1, DriverId = 10, RecordedAt = Now.AddSeconds(-90), Latitude = 10, Longitude = 106 });
        db.TripStops.Local.Single().Status = TripStopStatus.Completed;
        missing.WorkCompletedAt = Now;
        db.TransportRequests.Local.Single(r => r.Id == working.RequestId).Status = TransportRequestStatus.Cancelled;
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var refreshed = await Reader(db).ReadAsync(new());
        Assert.Equal(NotificationKinds.WaitingAssignment, Assert.Single(refreshed.Items).Kind);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData("anonymous", 401)] [InlineData("driver", 403)] [InlineData("staff", 403)] [InlineData("password-change", 403)]
    public async Task HttpFeedIsAnAdminReadProjection(string role, int expected)
    {
        using var factory = NewFactory(); using var client = factory.CreateClient();
        if (role == "driver") client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        if (role == "password-change") client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.TemporaryDriver, true));
        if (role == "staff")
        {
            var staff = new Account { Id = 20, Username = "staff-fixture", Role = AccountRole.Staff, MustChangePassword = false, PasswordHash = "fixture-only" };
            using var scope = factory.Services.CreateScope(); scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().Accounts.Add(staff);
            await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(staff));
        }
        using var response = await client.GetAsync("/api/notifications"); Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task HttpAdminGetsNoStoreRealRowsAndAnEmptySnapshotAfterTheyAreResolved()
    {
        using var factory = NewFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>(); SeedTrip(db, 1, Now); await db.SaveChangesAsync();
        }
        using var response = await client.GetAsync("/api/notifications?kind=WaitingAssignment&search=TRIP-1&pageSize=5");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<NotificationFeedResponse>())!;
        Assert.Equal(Now, result.GeneratedAt); Assert.Equal("TRIP-1", Assert.Single(result.Items).TripCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Trips.Single().Status = TripStatus.Assigned; await db.SaveChangesAsync();
        }
        var empty = (await client.GetFromJsonAsync<NotificationFeedResponse>("/api/notifications"))!;
        Assert.Equal(0, empty.Total); Assert.Equal(1, empty.Page); Assert.Empty(empty.Items);
        using var patch = await client.PatchAsync("/api/notifications", JsonContent.Create(new { IsRead = true }));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, patch.StatusCode);
    }

    [Theory]
    [InlineData("page=0")] [InlineData("page=10001")] [InlineData("page=no-number")]
    [InlineData("pageSize=0")] [InlineData("pageSize=51")] [InlineData("kind=NotAKind")]
    [InlineData("kind=999")] [InlineData("search=" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task HttpRejectsInvalidFilters(string query)
    {
        using var factory = NewFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var response = await client.GetAsync("/api/notifications?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
