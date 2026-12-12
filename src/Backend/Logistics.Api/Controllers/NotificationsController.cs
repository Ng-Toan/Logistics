using Logistics.Application.Notifications;
using Logistics.Contracts.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/notifications")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class NotificationsController(INotificationReadService service) : ControllerBase
{
    [HttpGet]
    public Task<NotificationFeedResponse> Read([FromQuery] NotificationFeedQuery query, CancellationToken ct)
        => service.ReadAsync(query, ct);
}
