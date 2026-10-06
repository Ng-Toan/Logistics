using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Logistics.Api;
using Logistics.Api.Realtime;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Logistics.IntegrationTests.Realtime;

public sealed class RealtimeConnectionTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("LOG17-integration-test-signing-key-32-chars");

    [Fact]
    public async Task TwoDriversAreIsolatedByTrip_AndAdminGetsOnlyJoinedTrip()
    {
        using var host = await CreateHostAsync();
        var server = host.GetTestServer();
        await using var driverA = CreateClient(server, Token(1, AccountRole.Driver));
        await using var driverB = CreateClient(server, Token(2, AccountRole.Driver));
        await using var adminA = CreateClient(server, Token(3, AccountRole.Admin));
        await using var adminB = CreateClient(server, Token(3, AccountRole.Admin));
        var adminALocation = new TaskCompletionSource<DriverLocationUpdated>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminBLocation = new TaskCompletionSource<DriverLocationUpdated>(TaskCreationOptions.RunContinuationsAsynchronously);
        var driverBReceived = 0;
        var adminAReceivedFromB = 0;
        adminA.On<DriverLocationUpdated>(nameof(DriverLocationUpdated), x =>
        {
            if (x.TripId == 22) Interlocked.Increment(ref adminAReceivedFromB);
            else adminALocation.TrySetResult(x);
        });
        adminB.On<DriverLocationUpdated>(nameof(DriverLocationUpdated), x => adminBLocation.TrySetResult(x));
        driverB.On<DriverLocationUpdated>(nameof(DriverLocationUpdated), _ => Interlocked.Increment(ref driverBReceived));

        await Task.WhenAll(driverA.StartAsync(), driverB.StartAsync(), adminA.StartAsync(), adminB.StartAsync());
        await driverA.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 11L);
        await driverB.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 22L);
        await adminA.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 11L);
        await adminB.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 22L);
        await Assert.ThrowsAsync<HubException>(() => driverB.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 11L));

        var stored = await driverA.InvokeAsync<DriverLocationUpdated>("SendLocation", new DriverLocationRequest(11, 10, 106, null, true));
        await host.Services.GetRequiredService<IRealtimeEventPublisher>().PublishLocationAsync(stored, CancellationToken.None);
        var received = await adminALocation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(11, received.TripId);
        await Task.Delay(250);
        Assert.Equal(0, driverBReceived);
        Assert.False(adminBLocation.Task.IsCompleted);

        var tripBLocation = await driverB.InvokeAsync<DriverLocationUpdated>("SendLocation",
            new DriverLocationRequest(22, 11, 107, null, true));
        await host.Services.GetRequiredService<IRealtimeEventPublisher>().PublishLocationAsync(tripBLocation, CancellationToken.None);
        Assert.Equal(22, (await adminBLocation.Task.WaitAsync(TimeSpan.FromSeconds(5))).TripId);
        await Task.Delay(250);
        Assert.Equal(0, adminAReceivedFromB);
        await Assert.ThrowsAsync<HubException>(() => driverB.InvokeAsync<DriverLocationUpdated>(
            "SendLocation", new DriverLocationRequest(11, 10, 106, null, true)));
    }

    [Fact]
    public async Task OfferEventsReachOnlyTheTargetDriverAccount()
    {
        using var host = await CreateHostAsync();
        var server = host.GetTestServer();
        await using var driverA = CreateClient(server, Token(1, AccountRole.Driver));
        await using var driverB = CreateClient(server, Token(2, AccountRole.Driver));
        var offerA = new TaskCompletionSource<NewAssignmentReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiredB = new TaskCompletionSource<AssignmentExpired>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wrongDriverEvents = 0;
        driverA.On<NewAssignmentReceived>(nameof(NewAssignmentReceived), x => offerA.TrySetResult(x));
        driverB.On<NewAssignmentReceived>(nameof(NewAssignmentReceived), _ => Interlocked.Increment(ref wrongDriverEvents));
        driverA.On<AssignmentExpired>(nameof(AssignmentExpired), _ => Interlocked.Increment(ref wrongDriverEvents));
        driverB.On<AssignmentExpired>(nameof(AssignmentExpired), x => expiredB.TrySetResult(x));
        await Task.WhenAll(driverA.StartAsync(), driverB.StartAsync());

        var publisher = new SignalRRealtimeEventPublisher(
            host.Services.GetRequiredService<IHubContext<LogisticsHub>>(), null!);
        var offer = new NewAssignmentReceived(101, 11, 1, DateTimeOffset.UtcNow.AddMinutes(5));
        var expired = new AssignmentExpired(202, 22, 2, DateTimeOffset.UtcNow);
        await publisher.PublishNewAssignmentAsync(1, offer, CancellationToken.None);
        await publisher.PublishAssignmentExpiredAsync(2, expired, CancellationToken.None);

        Assert.Equal(101, (await offerA.Task.WaitAsync(TimeSpan.FromSeconds(5))).OfferId);
        Assert.Equal(202, (await expiredB.Task.WaitAsync(TimeSpan.FromSeconds(5))).OfferId);
        await Task.Delay(250);
        Assert.Equal(0, wrongDriverEvents);
    }

    [Fact]
    public async Task PasswordChangeTokenCannotConnect()
    {
        using var host = await CreateHostAsync();
        var server = host.GetTestServer();
        await using var client = CreateClient(server, Token(1, AccountRole.Driver, "password_change"));
        await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync());
    }

    [Fact]
    public async Task ReconnectedClientCanRejoinAndRecoverSnapshot()
    {
        using var host = await CreateHostAsync();
        await using var driver = CreateClient(host.GetTestServer(), Token(1, AccountRole.Driver));
        await driver.StartAsync();
        await driver.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 11L);

        await driver.StopAsync();
        await driver.StartAsync();
        var snapshot = await driver.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", 11L);

        Assert.Equal(11, snapshot.TripId);
        Assert.Equal("TRIP-11", snapshot.TripCode);
    }

    private static async Task<IHost> CreateHostAsync()
    {
        var builder = new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddSignalR();
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<IRealtimeTripService, FakeTrips>();
                services.AddSingleton<IRealtimeEventPublisher, TestPublisher>();
                services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
                {
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true, ValidIssuer = "test",
                        ValidateAudience = true, ValidAudience = "test",
                        ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Key),
                        ValidateLifetime = true,
                        NameClaimType = ClaimTypes.Name,
                        RoleClaimType = ClaimTypes.Role
                    };
                });
                services.AddAuthorization(options => options.AddPolicy(AuthorizationPolicies.AccessTokenOnly,
                    policy => policy.RequireAuthenticatedUser().RequireClaim("token_purpose", "access")));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapHub<LogisticsHub>("/hubs/logistics"));
            }));
        return await builder.StartAsync();
    }

    private static HubConnection CreateClient(TestServer server, string token) =>
        new HubConnectionBuilder().WithUrl("http://localhost/hubs/logistics", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => server.CreateHandler();
            options.AccessTokenProvider = () => Task.FromResult<string?>(token);
        }).Build();

    private static string Token(long accountId, AccountRole role, string purpose = "access")
    {
        var token = new JwtSecurityToken("test", "test", [
            new Claim(ClaimTypes.NameIdentifier, accountId.ToString()),
            new Claim(ClaimTypes.Role, role.ToString()),
            new Claim("token_purpose", purpose)
        ], expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(
            new SymmetricSecurityKey(Key), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class FakeTrips : IRealtimeTripService
    {
        public Task<AccountRole> GetRealtimeRoleAsync(long accountId, CancellationToken cancellationToken) =>
            Task.FromResult(accountId == 3 ? AccountRole.Admin : AccountRole.Driver);
        public Task EnsureCanViewTripAsync(long accountId, long tripId, CancellationToken cancellationToken) =>
            accountId == 3 || (accountId == 1 && tripId == 11) || (accountId == 2 && tripId == 22)
                ? Task.CompletedTask : Task.FromException(new ForbiddenException("Wrong trip"));
        public async Task<TripRealtimeSnapshot> GetSnapshotAsync(long accountId, long tripId, CancellationToken cancellationToken)
        {
            await EnsureCanViewTripAsync(accountId, tripId, cancellationToken);
            return new TripRealtimeSnapshot(tripId, $"TRIP-{tripId}", "Assigned", null);
        }
        public async Task<DriverLocationUpdated> RecordLocationAsync(long accountId, DriverLocationRequest request, CancellationToken cancellationToken)
        {
            await EnsureCanViewTripAsync(accountId, request.TripId, cancellationToken);
            if (accountId == 3) throw new ForbiddenException("Admin cannot send GPS");
            return new DriverLocationUpdated(1, request.TripId, accountId, request.Latitude, request.Longitude,
                request.AccuracyMeters, DateTimeOffset.UtcNow, request.IsSimulated);
        }
    }

    private sealed class TestPublisher(IHubContext<LogisticsHub> hub) : IRealtimeEventPublisher
    {
        public Task PublishLocationAsync(DriverLocationUpdated update, CancellationToken cancellationToken) =>
            hub.Clients.Groups([$"trip:{update.TripId}:admin", $"trip:{update.TripId}:driver:{update.DriverId}"])
                .SendAsync(nameof(DriverLocationUpdated), update, cancellationToken);
        public Task PublishTripStatusAsync(TripStatusUpdated update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishNewAssignmentAsync(long driverAccountId, NewAssignmentReceived update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishAssignmentExpiredAsync(long driverAccountId, AssignmentExpired update, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
