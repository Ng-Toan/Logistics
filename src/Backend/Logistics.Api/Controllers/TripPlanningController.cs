using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class TripPlanningController(ITripPlanningService planning) : ControllerBase
{
    [HttpPost("api/transport-requests/{requestId:long:min(1)}/planning-route-suggestion")]
    public Task<RequestRouteSuggestion> RequestRoute(long requestId, CancellationToken token)
        => planning.SuggestRequestRouteAsync(requestId, token);

    [HttpPost("api/transport-requests/{requestId:long:min(1)}/planning-preview")]
    public Task<PlanningResult> RequestPreview(long requestId, PlanningInput input, CancellationToken token)
        => planning.PreviewRequestAsync(requestId, input.StartAt, token);

    [HttpPost("api/transport-requests/{requestId:long:min(1)}/planning-candidates")]
    public Task<IReadOnlyList<DriverPlanningResult>> RequestCandidates(long requestId, PlanningInput input, CancellationToken token)
        => planning.RequestCandidatesAsync(requestId, input.StartAt, token);

    [HttpGet("api/trips/{tripId:long:min(1)}/planning")]
    public Task<TripPlanningReadResponse> Read(long tripId, CancellationToken token) => planning.ReadTripPlanAsync(tripId, token);

    [HttpPost("api/trips/{tripId:long:min(1)}/planning-preview")]
    public Task<PlanningResult> TripPreview(long tripId, CancellationToken token) => planning.PreviewTripAsync(tripId, token);

    [HttpPut("api/trips/{tripId:long:min(1)}/planning")]
    public async Task<ActionResult<PlanningResult>> Apply(long tripId, ApplyTripPlanInput input, CancellationToken token)
    {
        if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var actorId))
            return Unauthorized();
        return Ok(await planning.ApplyAsync(tripId, input, actorId, token));
    }

    [HttpGet("api/trips/{tripId:long:min(1)}/assignment-candidates")]
    public Task<IReadOnlyList<DriverPlanningResult>> Candidates(long tripId, CancellationToken token) => planning.CandidatesAsync(tripId, token);

    [HttpPost("api/trips/{tripId:long:min(1)}/assigned-plan-preview")]
    public Task<AssignedReplanPreview> PreviewAssigned(long tripId, PlanningInput input, CancellationToken token)
        => planning.PreviewAssignedAsync(tripId, input.StartAt ?? throw new Logistics.Application.Common.Exceptions.BadRequestException("Cần giờ bắt đầu mới."), ActorId(), token);

    [HttpPut("api/trips/{tripId:long:min(1)}/assigned-plan")]
    public Task<PlanningResult> ReplanAssigned(long tripId, AssignedReplanInput input, CancellationToken token)
        => planning.ReplanAssignedAsync(tripId, input, ActorId(), token);

    private long ActorId() => long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id)
        ? id : throw new Logistics.Application.Common.Exceptions.ForbiddenException("Thiếu tài khoản thao tác.");

    [HttpGet("api/trips/{tripId:long:min(1)}/assignments")]
    public Task<IReadOnlyList<TripAssignmentHistory>> History(long tripId, CancellationToken token) => planning.HistoryAsync(tripId, token);
}
