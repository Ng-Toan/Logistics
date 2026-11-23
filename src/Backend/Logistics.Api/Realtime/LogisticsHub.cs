using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using Logistics.Api;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Logistics.Api.Realtime;

[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly, Roles = nameof(AccountRole.Admin) + "," + nameof(AccountRole.Driver))]
public sealed class LogisticsHub(
    IRealtimeTripService trips,
    IRealtimeEventPublisher publisher,
    IWebHostEnvironment environment,
    TimeProvider clock) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var accountId = AccountId();
        AccountRole role;
        try { role = await trips.GetRealtimeRoleAsync(accountId, Context.ConnectionAborted); }
        catch (ForbiddenException)
        {
            Context.Abort();
            return;
        }
        if (role == AccountRole.Driver)
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.DriverAccount(accountId));
        await base.OnConnectedAsync();
    }

    public async Task<TripRealtimeSnapshot> JoinTrip(long tripId)
    {
        try
        {
            var snapshot = await trips.GetSnapshotAsync(AccountId(), tripId, Context.ConnectionAborted);
            var role = await trips.GetRealtimeRoleAsync(AccountId(), Context.ConnectionAborted);
            var group = role == AccountRole.Admin
                ? RealtimeGroups.TripAdmin(tripId)
                : RealtimeGroups.TripDriver(tripId, AccountId());
            await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
            return snapshot;
        }
        catch (Exception e) when (e is ForbiddenException or NotFoundException or BadRequestException)
        {
            throw new HubException(e.Message);
        }
    }

    public async Task LeaveTrip(long tripId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.TripAdmin(tripId), Context.ConnectionAborted);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.TripDriver(tripId, AccountId()), Context.ConnectionAborted);
    }

    public async Task<DriverLocationUpdated> SendLocation(DriverLocationRequest request)
    {
        try
        {
            var update = await trips.RecordLocationAsync(AccountId(), request, Context.ConnectionAborted);
            return update;
        }
        catch (Exception e) when (e is ForbiddenException or BadRequestException)
        {
            throw new HubException(e.Message);
        }
    }

    // A transport demo only. It broadcasts the status already stored in the database.
    // It never accepts a client-selected status or updates Trip.Status.
    public async Task<TripStatusUpdated> SendDemoTripStatus(long tripId)
    {
        if (!environment.IsDevelopment()) throw new HubException("Chức năng thử nghiệm chỉ có trong Development.");
        try
        {
            var snapshot = await trips.GetSnapshotAsync(AccountId(), tripId, Context.ConnectionAborted);
            var update = new TripStatusUpdated(tripId, snapshot.Status, clock.GetUtcNow(), IsDemo: true);
            await publisher.PublishTripStatusAsync(update, Context.ConnectionAborted);
            return update;
        }
        catch (Exception e) when (e is ForbiddenException or NotFoundException or BadRequestException)
        {
            throw new HubException(e.Message);
        }
    }

    private long AccountId() => long.TryParse(
        Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? Context.User?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id)
        ? id : throw new HubException("Access token không có account ID hợp lệ.");
}
