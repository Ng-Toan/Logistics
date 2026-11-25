namespace Logistics.Admin.Wpf.Services;
public interface IDirectAssignmentApiClient
{
    Task AssignAsync(long tripId, long driverId, long rowVersion, string basis, CancellationToken token = default);
}
