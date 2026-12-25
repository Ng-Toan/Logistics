using Logistics.Application.Dashboard;
using Logistics.Contracts.Dashboard;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/dashboard")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class DashboardController(IDashboardReadService service) : ControllerBase
{
    [HttpGet("operations")]
    public Task<DashboardOperationsResponse> Operations(
        [FromQuery] int days = 7,
        CancellationToken cancellationToken = default) =>
        service.ReadAsync(days, cancellationToken);
}
