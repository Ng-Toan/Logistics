using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Dashboard;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Dashboard;

public sealed class DashboardHttpTests
{
    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("driver", 403)]
    [InlineData("staff", 403)]
    [InlineData("password-change", 403)]
    public async Task OperationsRequiresAnAdminAccessSession(string role, int expected)
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        if (role == "driver") client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        if (role == "password-change") client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.TemporaryDriver, true));
        if (role == "staff")
        {
            var staff = new Account { Id = 20, Username = "staff-fixture", Role = AccountRole.Staff,
                MustChangePassword = false, PasswordHash = "fixture-only" };
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Add(staff);
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(staff));
        }
        using var response = await client.GetAsync("/api/dashboard/operations");
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task AdminReadsPersistedInMemoryDataWithoutChangingTripsAssignmentsOrAudit()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Drivers.Add(new Driver { Id = 21, AccountId = 2, FullName = "Driver HTTP fixture" });
            var trip = DashboardReadServiceTests.SeedTrip(db, 31, DateTimeOffset.UtcNow, TripStatus.InProgress);
            trip.ActualStartAt = DateTimeOffset.UtcNow;
            trip.CurrentDriverId = 21;
            db.TripAssignments.Add(new TripAssignment { Id = 32, TripId = 31, DriverId = 21 });
            await db.SaveChangesAsync();
        }
        using var response = await client.GetAsync("/api/dashboard/operations");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<DashboardOperationsResponse>())!;
        Assert.Equal(1, result.TripsToday);
        Assert.Equal(1, result.WorkingDrivers);
        Assert.Equal(1, result.ActiveDrivers);
        Assert.Equal("TRIP-31", Assert.Single(result.Trips).TripCode);
        Assert.NotNull(result.Insights);
        Assert.Equal(7, result.Insights.DailyValues.Count);
        Assert.Equal(7, result.Insights.DailyTripCounts.Count);
        Assert.Equal(8, result.Insights.TodayTripStatuses.Count);
        Assert.NotNull(result.Insights.PendingWork);
        Assert.True(result.Insights.PendingWork!.InternalReviewEnabled);
        Assert.Equal(0m, result.Insights.CompletedValueToday);
        Assert.Equal(31, Assert.Single(result.Insights.LiveTrips).TripId);
        Assert.Null(result.Insights.LiveTrips[0].Position);
        Assert.Equal("MissingGps", Assert.Single(result.Insights.Alerts).Kind);
        using var read = factory.Services.CreateScope();
        var persisted = read.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        Assert.Equal(7, persisted.Trips.Single().RowVersion);
        Assert.Single(persisted.TripAssignments);
        Assert.Empty(persisted.AuditLogs);
    }

    [Theory]
    [InlineData(14, HttpStatusCode.OK)]
    [InlineData(30, HttpStatusCode.OK)]
    [InlineData(10, HttpStatusCode.BadRequest)]
    public async Task OperationsSupportsAllowedTrendDaysAndRejectsInvalidValues(int days, HttpStatusCode expected)
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        using var response = await client.GetAsync($"/api/dashboard/operations?days={days}");
        Assert.Equal(expected, response.StatusCode);

        if (expected == HttpStatusCode.OK)
        {
            var result = (await response.Content.ReadFromJsonAsync<DashboardOperationsResponse>())!;
            Assert.NotNull(result.Insights);
            Assert.Equal(days, result.Insights!.TrendDays);
            Assert.Equal(days, result.Insights.DailyValues.Count);
            Assert.Equal(days, result.Insights.DailyTripCounts.Count);
        }
    }
}
