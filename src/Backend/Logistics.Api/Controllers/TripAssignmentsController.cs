using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Trips;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/trips/{tripId:long:min(1)}/assignments")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class TripAssignmentsController(IDirectAssignmentService assignments) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Assign(long tripId, DirectAssignmentInput input, CancellationToken cancellationToken)
    {
        var identity = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!long.TryParse(identity, out var actorId)) return Unauthorized();
        var id = await assignments.AssignAsync(tripId, input.DriverId, actorId, cancellationToken);
        return Ok(new { AssignmentId = id, TripId = tripId, input.DriverId, Status = "ASSIGNED" });
    }
}

public sealed record DirectAssignmentInput(long DriverId);
