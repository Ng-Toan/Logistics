using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.Staff;
using Logistics.Domain.Enums;

namespace Logistics.Api.Staff;

internal sealed class HttpStaffWorkflowActor(IHttpContextAccessor accessor) : IStaffWorkflowActor
{
    private ClaimsPrincipal? AccessUser => accessor.HttpContext?.User is { } user
        && user.Identity?.IsAuthenticated == true && user.HasClaim("token_purpose", "access") ? user : null;

    public long? AccountId => long.TryParse(AccessUser?.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? AccessUser?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id) && id > 0 ? id : null;

    public AccountRole? Role => AccessUser is { } user
        ? user.IsInRole(nameof(AccountRole.Staff)) ? AccountRole.Staff
            : user.IsInRole(nameof(AccountRole.Admin)) ? AccountRole.Admin : null
        : null;
}
