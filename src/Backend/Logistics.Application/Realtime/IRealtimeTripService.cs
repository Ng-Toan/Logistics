using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;

namespace Logistics.Application.Realtime;

public interface IRealtimeTripService
{
    Task<AccountRole> GetRealtimeRoleAsync(long accountId, CancellationToken cancellationToken);
    Task EnsureCanViewTripAsync(long accountId, long tripId, CancellationToken cancellationToken);
    Task<TripRealtimeSnapshot> GetSnapshotAsync(long accountId, long tripId, CancellationToken cancellationToken);
    Task<DriverLocationUpdated> RecordLocationAsync(long accountId, DriverLocationRequest request, CancellationToken cancellationToken);
}

public interface IRealtimeEventPublisher
{
    Task PublishLocationAsync(DriverLocationUpdated update, CancellationToken cancellationToken);
    Task PublishTripStatusAsync(TripStatusUpdated update, CancellationToken cancellationToken);
    Task PublishNewAssignmentAsync(long driverAccountId, NewAssignmentReceived update, CancellationToken cancellationToken);
    Task PublishAssignmentExpiredAsync(long driverAccountId, AssignmentExpired update, CancellationToken cancellationToken);
}
