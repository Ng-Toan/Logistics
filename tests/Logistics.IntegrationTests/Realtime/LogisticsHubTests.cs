using System.Security.Claims;
using Logistics.Api;
using Logistics.Api.Realtime;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;

namespace Logistics.IntegrationTests.Realtime;

public sealed class LogisticsHubTests
{
    [Fact]
    public async Task DriverCanJoinOnlyItsAssignedTrip_AndGroupsStaySeparate()
    {
        var service = new FakeTrips();
        var groups = new CapturingGroups();
        var hub = NewHub(service, new CapturingPublisher(), groups);

        var snapshot = await hub.JoinTrip(11);
        Assert.Equal(11, snapshot.TripId);
        Assert.Contains("trip:11:driver:7", groups.Joined);

        await Assert.ThrowsAsync<HubException>(() => hub.JoinTrip(22));
        Assert.DoesNotContain("trip:22:driver:7", groups.Joined);
        Assert.DoesNotContain("trip:22:admin", groups.Joined);
    }

    [Fact]
    public async Task FailedGpsWriteNeverPublishesLocation()
    {
        var service = new FakeTrips { RejectLocation = true };
        var publisher = new CapturingPublisher();
        var hub = NewHub(service, publisher, new CapturingGroups());

        await Assert.ThrowsAsync<HubException>(() => hub.SendLocation(new DriverLocationRequest(22, 10, 106, null, true)));
        Assert.Empty(publisher.Locations);
    }

    [Fact]
    public async Task SuccessfulGpsWriteReturnsSavedEventWithoutPublishingInsideHub()
    {
        var publisher = new CapturingPublisher();
        var hub = NewHub(new FakeTrips(), publisher, new CapturingGroups());
        var update = await hub.SendLocation(new DriverLocationRequest(11, 10, 106, null, true));
        Assert.Equal(11, update.TripId);
        Assert.Empty(publisher.Locations);
    }

    [Fact]
    public void HubRequiresAnAccessToken()
    {
        var policy = Assert.Single(typeof(LogisticsHub).GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>()).Policy;
        Assert.Equal(AuthorizationPolicies.AccessTokenOnly, policy);
    }

    private static LogisticsHub NewHub(FakeTrips trips, CapturingPublisher publisher, CapturingGroups groups)
    {
        var hub = new LogisticsHub(trips, publisher, new FakeEnvironment(), TimeProvider.System)
        {
            Context = new FakeContext(),
            Groups = groups
        };
        return hub;
    }

    private sealed class FakeTrips : IRealtimeTripService
    {
        public bool RejectLocation { get; init; }
        public Task<AccountRole> GetRealtimeRoleAsync(long accountId, CancellationToken cancellationToken) =>
            Task.FromResult(AccountRole.Driver);
        public Task EnsureCanViewTripAsync(long accountId, long tripId, CancellationToken cancellationToken) =>
            tripId == 11 ? Task.CompletedTask : Task.FromException(new ForbiddenException("Wrong trip"));
        public async Task<TripRealtimeSnapshot> GetSnapshotAsync(long accountId, long tripId, CancellationToken cancellationToken)
        {
            await EnsureCanViewTripAsync(accountId, tripId, cancellationToken);
            return new TripRealtimeSnapshot(tripId, "TRIP-11", "Assigned", null);
        }
        public Task<DriverLocationUpdated> RecordLocationAsync(long accountId, DriverLocationRequest request, CancellationToken cancellationToken) =>
            RejectLocation || request.TripId != 11
                ? Task.FromException<DriverLocationUpdated>(new ForbiddenException("Wrong trip"))
                : Task.FromResult(new DriverLocationUpdated(1, 11, 5, request.Latitude, request.Longitude, request.AccuracyMeters, DateTimeOffset.UtcNow, request.IsSimulated));
    }

    private sealed class CapturingPublisher : IRealtimeEventPublisher
    {
        public List<DriverLocationUpdated> Locations { get; } = [];
        public Task PublishLocationAsync(DriverLocationUpdated update, CancellationToken cancellationToken)
        {
            Locations.Add(update);
            return Task.CompletedTask;
        }
        public Task PublishTripStatusAsync(TripStatusUpdated update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishNewAssignmentAsync(long driverAccountId, NewAssignmentReceived update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishAssignmentExpiredAsync(long driverAccountId, AssignmentExpired update, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CapturingGroups : IGroupManager
    {
        public List<string> Joined { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Add(groupName);
            return Task.CompletedTask;
        }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Remove(groupName);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeContext : HubCallerContext
    {
        public override string ConnectionId => "test-connection";
        public override string? UserIdentifier => "7";
        public override ClaimsPrincipal User { get; } = new(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, "Driver")], "Test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class FakeEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
