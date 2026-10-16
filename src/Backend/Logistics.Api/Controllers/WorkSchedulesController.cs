using Logistics.Api;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Contracts.Schedules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[Route("api/work-schedules")]
public sealed class WorkSchedulesController(
    IWorkScheduleReadService workScheduleReadService,
    TimeProvider timeProvider) : ControllerBase
{
    [HttpGet("week")]
    public Task<WorkScheduleWeekResponse> GetWeek(
        [FromQuery] DateOnly? date,
        CancellationToken cancellationToken)
    {
        var selectedDate = date
            ?? DateOnly.FromDateTime(timeProvider.GetUtcNow()
                .ToOffset(TimeSpan.FromHours(7)).DateTime);
        return workScheduleReadService.GetWeekAsync(selectedDate, cancellationToken);
    }
}
