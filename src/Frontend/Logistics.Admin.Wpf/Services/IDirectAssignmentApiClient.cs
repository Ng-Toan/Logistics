namespace Logistics.Admin.Wpf.Services;
public interface IDirectAssignmentApiClient
{
    Task AssignAsync(long tripId, long driverId, CancellationToken token = default);
}
