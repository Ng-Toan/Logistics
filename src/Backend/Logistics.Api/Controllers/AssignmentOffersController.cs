using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
namespace Logistics.Api.Controllers;

// Explicitly retire stale clients rather than accepting driver consent.
[ApiController]
[Route("api/assignment-offers")]
[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
public sealed class AssignmentOffersController : ControllerBase
{
    [HttpPost]
    [HttpPost("{offerId:long}/accept")]
    public IActionResult Retired() => long.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out _) ? StatusCode(410, new { message = "Luồng lời mời đã được thay bằng phân công trực tiếp." }) : Unauthorized();
}