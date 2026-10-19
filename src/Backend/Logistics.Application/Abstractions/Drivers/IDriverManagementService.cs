using Logistics.Contracts.Drivers;

namespace Logistics.Application.Abstractions.Drivers;

public interface IDriverManagementService
{
    Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(
        string? search,
        string? accountStatus,
        string? employmentStatus,
        string? readiness,
        long? vehicleTypeId,
        CancellationToken cancellationToken = default);

    Task<DriverDetailResponse> GetDriverAsync(long driverId, CancellationToken cancellationToken = default);

    Task<MyDriverProfileResponse> GetMyProfileAsync(long driverAccountId, CancellationToken cancellationToken = default);

    Task<DriverCreatedResponse> CreateDriverAsync(
        CreateDriverRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default);

    Task<DriverDetailResponse> UpdateDriverAsync(
        long driverId,
        UpdateDriverRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default);

    Task<DriverAccountActionResponse> LockDriverAccountAsync(
        long driverId,
        LockDriverAccountRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default);

    Task<DriverAccountActionResponse> UnlockDriverAccountAsync(
        long driverId,
        UnlockDriverAccountRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default);

    Task<DriverDetailResponse> SetDriverReadinessAsync(
        long driverId,
        bool isReady,
        long adminAccountId,
        CancellationToken cancellationToken = default);

    Task<DriverDetailResponse> SetMyReadinessAsync(
        long driverAccountId,
        bool isReady,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypeOptionsAsync(
        CancellationToken cancellationToken = default);
}
