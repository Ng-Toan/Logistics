using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Api;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Contracts.Drivers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[Route("api/drivers")]
public sealed class DriversController(IDriverManagementService driverManagementService) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<DriverListItemResponse>> GetDrivers(
        [FromQuery] string? search,
        [FromQuery] string? accountStatus,
        [FromQuery] string? employmentStatus,
        [FromQuery] string? readiness,
        [FromQuery] long? vehicleTypeId,
        CancellationToken cancellationToken) =>
        driverManagementService.GetDriversAsync(search, accountStatus, employmentStatus, readiness, vehicleTypeId, cancellationToken);

    [HttpGet("vehicle-types")]
    public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypes(CancellationToken cancellationToken) =>
        driverManagementService.GetVehicleTypeOptionsAsync(cancellationToken);

    [HttpGet("{driverId:long}")]
    public Task<DriverDetailResponse> GetDriver(long driverId, CancellationToken cancellationToken) =>
        driverManagementService.GetDriverAsync(driverId, cancellationToken);

    [HttpPost]
    public async Task<IActionResult> CreateDriver(CreateDriverRequest request, CancellationToken cancellationToken)
    {
        var response = await driverManagementService.CreateDriverAsync(request, GetAdminAccountId(), cancellationToken);
        return CreatedAtAction(nameof(GetDriver), new { driverId = response.Driver.Id }, response);
    }

    [HttpPut("{driverId:long}")]
    public Task<DriverDetailResponse> UpdateDriver(long driverId, UpdateDriverRequest request, CancellationToken cancellationToken) =>
        driverManagementService.UpdateDriverAsync(driverId, request, GetAdminAccountId(), cancellationToken);

    [HttpPost("{driverId:long}/lock")]
    public Task<DriverAccountActionResponse> LockDriver(long driverId, LockDriverAccountRequest request, CancellationToken cancellationToken) =>
        driverManagementService.LockDriverAccountAsync(driverId, request, GetAdminAccountId(), cancellationToken);

    [HttpPost("{driverId:long}/unlock")]
    public Task<DriverAccountActionResponse> UnlockDriver(long driverId, UnlockDriverAccountRequest request, CancellationToken cancellationToken) =>
        driverManagementService.UnlockDriverAccountAsync(driverId, request, GetAdminAccountId(), cancellationToken);

    [HttpPut("{driverId:long}/readiness")]
    public Task<DriverDetailResponse> SetReadiness(long driverId, SetDriverReadinessRequest request, CancellationToken cancellationToken) =>
        driverManagementService.SetDriverReadinessAsync(driverId, request.IsReady, GetAdminAccountId(), cancellationToken);

    private long GetAdminAccountId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(value, out var accountId)
            ? accountId
            : throw new UnauthorizedAccessException("Access token không chứa định danh Admin hợp lệ.");
    }
}
