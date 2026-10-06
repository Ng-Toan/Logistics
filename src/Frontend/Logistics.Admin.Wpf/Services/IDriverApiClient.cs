using Logistics.Contracts.Drivers;

namespace Logistics.Admin.Wpf.Services;

public interface IDriverApiClient
{
    Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypesAsync(CancellationToken cancellationToken = default);
    Task<DriverDetailResponse> GetDriverAsync(long id, CancellationToken cancellationToken = default);
    Task<DriverCreatedResponse> CreateAsync(CreateDriverRequest request, CancellationToken cancellationToken = default);
    Task<DriverDetailResponse> UpdateAsync(long id, UpdateDriverRequest request, CancellationToken cancellationToken = default);
    Task<DriverAccountActionResponse> LockAsync(long id, LockDriverAccountRequest request, CancellationToken cancellationToken = default);
    Task<DriverAccountActionResponse> UnlockAsync(long id, UnlockDriverAccountRequest request, CancellationToken cancellationToken = default);
    Task<DriverDetailResponse> SetReadinessAsync(long id, bool isReady, CancellationToken cancellationToken = default);
}
