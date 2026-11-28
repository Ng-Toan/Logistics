namespace Logistics.Application.Trips;

public interface IDirectAssignmentService
{
    Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken);
    Task<long> AssignAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, CancellationToken token);
    Task<long> AssignAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, string chainBasis, CancellationToken token)
        => AssignAsync(tripId, driverId, actorId, rowVersion, basis, token);
}
