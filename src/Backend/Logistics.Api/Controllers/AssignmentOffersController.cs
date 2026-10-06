using System.Security.Claims;
using Logistics.Api;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/assignment-offers")]
public sealed class AssignmentOffersController(IAssignmentOfferLifecycle lifecycle) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<NewAssignmentReceived> Create(CreateAssignmentOfferRequest request, CancellationToken cancellationToken) =>
        lifecycle.CreateAsync(request.TripId, request.DriverId, cancellationToken);

    [HttpPost("{offerId:long}/accept")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public async Task<IActionResult> Accept(long offerId, CancellationToken cancellationToken)
    {
        var accountId = long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await lifecycle.AcceptAsync(accountId, offerId, cancellationToken);
        return NoContent();
    }
}

public sealed record CreateAssignmentOfferRequest(long TripId, long DriverId);
