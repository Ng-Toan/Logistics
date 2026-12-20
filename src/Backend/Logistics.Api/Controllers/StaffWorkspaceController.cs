using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController, Route("api/staff/workspace"), Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
public sealed class StaffWorkspaceController(IStaffWorkspaceService workspace) : ControllerBase
{
    [HttpGet("profile")]
    public Task<StaffProfileResponse> Profile(CancellationToken ct) => workspace.ProfileAsync(ct);
    [HttpGet("dashboard")]
    public Task<StaffDashboardResponse> Dashboard(CancellationToken ct) => workspace.DashboardAsync(ct);
    [HttpGet("notifications")]
    public Task<StaffNotificationResponse> Notifications(CancellationToken ct) => workspace.NotificationsAsync(ct);
    [HttpPost("notifications/read")]
    public Task<StaffNotificationResponse> Read(StaffNotificationReadRequest input, CancellationToken ct) => workspace.MarkReadAsync(input, ct);
}
