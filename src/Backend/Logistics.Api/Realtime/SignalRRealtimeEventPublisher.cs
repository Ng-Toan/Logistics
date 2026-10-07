using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.SignalR;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api.Realtime;

internal sealed class SignalRRealtimeEventPublisher(IHubContext<LogisticsHub> hub, LogisticsDbContext db) : IRealtimeEventPublisher
{
    public async Task PublishLocationAsync(DriverLocationUpdated update, CancellationToken cancellationToken)
    {
        var groups = await CurrentTripGroupsAsync(update.TripId, cancellationToken);
        await hub.Clients.Groups(groups).SendAsync(nameof(DriverLocationUpdated), update, cancellationToken);
    }

    public async Task PublishTripStatusAsync(TripStatusUpdated update, CancellationToken cancellationToken)
    {
        var groups = await CurrentTripGroupsAsync(update.TripId, cancellationToken);
        await hub.Clients.Groups(groups).SendAsync(nameof(TripStatusUpdated), update, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> CurrentTripGroupsAsync(long tripId, CancellationToken cancellationToken)
    {
        var driverAccountId = await db.TripAssignments.AsNoTracking()
            .Where(a => a.TripId == tripId && a.IsCurrent)
            .Select(a => (long?)a.Driver.AccountId)
            .SingleOrDefaultAsync(cancellationToken);
        return driverAccountId is long accountId
            ? [RealtimeGroups.TripAdmin(tripId), RealtimeGroups.TripDriver(tripId, accountId)]
            : [RealtimeGroups.TripAdmin(tripId)];
    }

    public Task PublishNewAssignmentAsync(long driverAccountId, NewAssignmentReceived update, CancellationToken cancellationToken) =>
        hub.Clients.Group(RealtimeGroups.DriverAccount(driverAccountId))
            .SendAsync(nameof(NewAssignmentReceived), update, cancellationToken);

    public Task PublishAssignmentExpiredAsync(long driverAccountId, AssignmentExpired update, CancellationToken cancellationToken) =>
        hub.Clients.Group(RealtimeGroups.DriverAccount(driverAccountId))
            .SendAsync(nameof(AssignmentExpired), update, cancellationToken);
}
