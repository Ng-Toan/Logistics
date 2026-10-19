using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Contracts.Schedules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DriverOnly)]
[Route("api/driver/me/work-schedules")]
public sealed class DriverScheduleController(
    IWorkScheduleReadService schedules,
    TimeProvider clock) : ControllerBase
{
    [HttpGet("week")]
    public Task<WorkScheduleWeekResponse> GetWeek([FromQuery] DateOnly? date, CancellationToken cancellationToken)
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!long.TryParse(value, out var accountId))
            throw new UnauthorizedAccessException("Access token không chứa định danh Driver hợp lệ.");
        var selected = date ?? DateOnly.FromDateTime(clock.GetUtcNow()
            .ToOffset(TimeSpan.FromHours(7)).DateTime);
        return schedules.GetMyPublishedWeekAsync(accountId, selected, cancellationToken);
    }
}
