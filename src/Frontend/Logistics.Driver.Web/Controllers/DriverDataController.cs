using System.Security.Claims;
using Logistics.Driver.Web.Services;
using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
[Route("driver-data")]
public sealed class DriverDataController(DriverAuthApiClient api, DriverSessionStore sessions, DriverGpsClient gps) : Controller
{
    [HttpGet("profile")]
    public async Task<IActionResult> Profile(CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        try { return Json(await api.GetMyProfileAsync(session!.AccessToken, cancellationToken)); }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không kết nối được Backend. Hãy thử tải lại." }); }
    }

    [HttpGet("schedule/week")]
    public async Task<IActionResult> ScheduleWeek([FromQuery] DateOnly? date, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        try { return Json(await api.GetMyScheduleWeekAsync(session!.AccessToken, date, cancellationToken)); }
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

    [HttpGet("gps/session")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult GpsSession() => TrySession(out _) ? NoContent() : Unauthorized();

    [HttpGet("gps/trips")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GpsTrips(CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        try { return Json(await api.GetMyRealtimeTripsAsync(session!.AccessToken, cancellationToken)); }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không tải được chuyến đang phân công. Hãy thử lại." }); }
    }

    [HttpPost("gps/location")]
    public async Task<IActionResult> GpsLocation([FromBody] DriverGpsLocationRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        if (request is null || request.TripId <= 0 || request.Latitude is < -90 or > 90 ||
            request.Longitude is < -180 or > 180 || request.AccuracyMeters is < 0)
            return BadRequest(new { message = "Vị trí GPS không hợp lệ." });
        try
        {
            var update = await gps.SendAsync(session!.AccessToken,
                new DriverLocationRequest(request.TripId, request.Latitude, request.Longitude,
                    request.AccuracyMeters, IsSimulated: false), cancellationToken);
            return Json(new { recordedAt = update.RecordedAt });
        }
        catch (HubException error) { return UnprocessableEntity(new { message = error.Message }); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException)
        { return StatusCode(503, new { message = "Mất kết nối với Backend. Vị trí chưa được xác nhận." }); }
    }

    private bool TrySession(out DriverSession? session) =>
        sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out session) &&
        session is { MustChangePassword: false };
}

public sealed record ReadinessChangeRequest(string Status);
public sealed record DriverGpsLocationRequest(long TripId, decimal Latitude, decimal Longitude, decimal? AccuracyMeters);
