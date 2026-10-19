using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Contracts.Drivers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DriverOnly)]
[Route("api/driver/me")]
public sealed class DriverSelfController(IDriverManagementService driverManagementService) : ControllerBase
{
    [HttpGet("profile")]
    public Task<MyDriverProfileResponse> GetProfile(CancellationToken cancellationToken) =>
        driverManagementService.GetMyProfileAsync(GetAccountId(), cancellationToken);

    [HttpPut("readiness")]
    public Task<DriverDetailResponse> SetReadiness(SetDriverReadinessRequest request, CancellationToken cancellationToken)
    {
        return driverManagementService.SetMyReadinessAsync(GetAccountId(), request.IsReady, cancellationToken);
    }

    private long GetAccountId()
    {
        var accountIdText = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(accountIdText, out var accountId)
            ? accountId
            : throw new UnauthorizedAccessException("Access token không chứa định danh Driver hợp lệ.");
    }
}
