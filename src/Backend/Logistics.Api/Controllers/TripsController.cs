using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/trips")]
public sealed class TripsController(ITripManagementService trips) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("eligible-requests")]
    public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequests(CancellationToken token)
        => trips.EligibleRequestsAsync(token);

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet]
    public Task<IReadOnlyList<TripSummaryResponse>> List(CancellationToken token)
        => trips.ListAsync(token);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("eligible-requests/{requestId:long:min(1)}")]
    public Task<TripCreatePreviewResponse> Preview(long requestId, CancellationToken token)
        => trips.PreviewAsync(requestId, token);

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("{id:long:min(1)}")]
    public Task<TripDetailResponse> Get(long id, CancellationToken token)
        => trips.GetAsync(id, token);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost]
    public async Task<ActionResult<TripDetailResponse>> Create(CreateTripRequest input, CancellationToken token)
    {
        var created = await trips.CreateAsync(input, ActorId(), token);
        return CreatedAtAction(nameof(Get), new { id = created.Trip.Id }, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("{id:long:min(1)}/planned-time")]
    public Task<TripDetailResponse> UpdateTime(long id, UpdateTripTimeRequest input, CancellationToken token)
        => trips.UpdateTimeAsync(id, input, ActorId(), token);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/cancel-framework")]
    public Task<TripDetailResponse> CancelFramework(long id, CancelFrameworkTripRequest input, CancellationToken token)
        => trips.CancelFrameworkAsync(id, input, ActorId(), token);

    private long ActorId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(value, out var id) && id > 0 ? id
            : throw new UnauthorizedAccessException("Access token không có định danh Admin hợp lệ.");
    }
}
