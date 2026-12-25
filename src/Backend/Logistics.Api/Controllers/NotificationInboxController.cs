using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Notifications;
using Logistics.Contracts.Notifications;
using Logistics.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/notifications/inbox")]
[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly, Roles = nameof(AccountRole.Admin) + "," + nameof(AccountRole.Driver))]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class NotificationInboxController(INotificationInboxService service) : ControllerBase
{
    [HttpGet]
    public Task<NotificationInboxResponse> ReadInbox(
        [FromQuery] NotificationInboxQuery query,
        CancellationToken ct) =>
        service.ReadInboxAsync(CurrentAccountId(), query, ct);

    [HttpGet("unread-count")]
    public Task<NotificationUnreadCountResponse> GetUnreadCount(CancellationToken ct) =>
        service.GetUnreadCountAsync(CurrentAccountId(), ct);

    [HttpPost("{id:long:min(1)}/read")]
    public Task<NotificationMarkReadResponse> MarkRead(long id, CancellationToken ct) =>
        service.MarkReadAsync(CurrentAccountId(), id, ct);

    [HttpPost("read-all")]
    public Task<NotificationMarkAllReadResponse> MarkAllRead(CancellationToken ct) =>
        service.MarkAllReadAsync(CurrentAccountId(), ct);

    private long CurrentAccountId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);

        return long.TryParse(raw, out var accountId) && accountId > 0
            ? accountId
            : throw new UnauthorizedAccessException("Access token không có account ID hợp lệ.");
    }
}
