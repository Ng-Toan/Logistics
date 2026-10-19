using System.Security.Claims;
using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
[Route("driver-data")]
public sealed class DriverDataController(DriverAuthApiClient api, DriverSessionStore sessions) : Controller
{
    [HttpGet("profile")]
    public async Task<IActionResult> Profile(CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        try { return Json(await api.GetMyProfileAsync(session!.AccessToken, cancellationToken)); }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không kết nối được Backend. Hãy thử tải lại." }); }
    }

    [HttpPost("readiness")]
    public async Task<IActionResult> Readiness([FromBody] ReadinessChangeRequest? request, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        if (request?.Status is not ("READY" or "NOT_READY"))
            return BadRequest(new { message = "Chỉ có thể chọn READY hoặc NOT_READY." });
        try
        {
            var response = await api.SetMyReadinessAsync(session!.AccessToken, request.Status == "READY", cancellationToken);
            return Json(new { readiness = response.Readiness });
        }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không kết nối được Backend. Trạng thái chưa được xác nhận." }); }
    }

    private bool TrySession(out DriverSession? session) =>
        sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out session) &&
        session is { MustChangePassword: false };
}

public sealed record ReadinessChangeRequest(string Status);
