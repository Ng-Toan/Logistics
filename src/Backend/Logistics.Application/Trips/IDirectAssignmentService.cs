namespace Logistics.Application.Trips;

public interface IDirectAssignmentService
{
    Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken);
}
