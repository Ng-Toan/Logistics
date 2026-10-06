using Logistics.Contracts.Realtime;

namespace Logistics.Application.Realtime;

public interface IAssignmentOfferLifecycle
{
    Task<NewAssignmentReceived> CreateAsync(long tripId, long driverId, CancellationToken cancellationToken);
    Task AcceptAsync(long accountId, long offerId, CancellationToken cancellationToken);
    Task<bool> ExpireOneAsync(CancellationToken cancellationToken);
}
