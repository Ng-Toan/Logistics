using Logistics.Api;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Contracts.Schedules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[Route("api/work-schedules")]
public sealed class WorkSchedulesController(
    IWorkScheduleReadService workScheduleReadService,
    IWorkScheduleWriteService workScheduleWriteService,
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

    [HttpPost]
    public Task<WorkScheduleWeekResponse> Create(
        CreateWorkScheduleRequest request, CancellationToken cancellationToken) =>
        workScheduleWriteService.CreateAsync(request, AdminId(), cancellationToken);

    [HttpPost("{scheduleId:long}/entries")]
    public Task<WorkScheduleWeekResponse> AddEntry(
        long scheduleId, AddWorkScheduleEntryRequest request, CancellationToken cancellationToken) =>
        workScheduleWriteService.AddEntryAsync(scheduleId, request, AdminId(), cancellationToken);

    [HttpPut("{scheduleId:long}/entries/{entryId:long}")]
    public Task<WorkScheduleWeekResponse> UpdateEntry(
        long scheduleId, long entryId, UpdateWorkScheduleEntryRequest request,
        CancellationToken cancellationToken) =>
        workScheduleWriteService.UpdateEntryAsync(scheduleId, entryId, request, AdminId(), cancellationToken);

    [HttpDelete("{scheduleId:long}/entries/{entryId:long}")]
    public Task<WorkScheduleWeekResponse> DeleteEntry(
        long scheduleId, long entryId, [FromBody] DeleteWorkScheduleEntryRequest request,
        CancellationToken cancellationToken) =>
        workScheduleWriteService.DeleteEntryAsync(scheduleId, entryId, request, AdminId(), cancellationToken);

    [HttpPost("{scheduleId:long}/publish")]
    public Task<WorkScheduleWeekResponse> Publish(
        long scheduleId, PublishWorkScheduleRequest request,
        CancellationToken cancellationToken) =>
        workScheduleWriteService.PublishAsync(scheduleId, request, AdminId(), cancellationToken);

    [HttpPost("day-offs")]
    public Task<CreateScheduleDayOffResponse> CreateDayOff(
        CreateScheduleDayOffRequest request, CancellationToken cancellationToken) =>
        workScheduleWriteService.CreateDayOffAsync(request, AdminId(), cancellationToken);

    private long AdminId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(value, out var accountId)
            ? accountId
            : throw new UnauthorizedAccessException("Access token không chứa định danh Admin hợp lệ.");
    }
}
