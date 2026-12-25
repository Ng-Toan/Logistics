using System.Security.Claims;
using Logistics.Contracts.Notifications;
using Logistics.Contracts.Realtime;
using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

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
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không kết nối được máy chủ. Hãy thử tải lại." }); }
    }

    [HttpGet("schedule/week")]
    public async Task<IActionResult> ScheduleWeek([FromQuery] DateOnly? date, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session)) return Unauthorized();
        try { return Json(await api.GetMyScheduleWeekAsync(session!.AccessToken, date, cancellationToken)); }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "Không kết nối được máy chủ. Hãy thử tải lại." }); }
    }

    [HttpGet("payroll")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Payroll([FromQuery] string? month, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session))
        {
            return Unauthorized();
        }

        try
        {
            return Json(await api.GetMyPayrollAsync(session!.AccessToken, month, cancellationToken));
        }
        catch (DriverApiException error)
        {
            return StatusCode((int)error.StatusCode, new { message = error.SafeMessage });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "Không kết nối được máy chủ. Hãy thử tải lại." });
        }
    }

    [HttpGet("notifications")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Notifications(
        [FromQuery] string? type,
        [FromQuery] bool unreadOnly = false,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session))
        {
            return Unauthorized();
        }

        try
        {
            var query = new NotificationInboxQuery
            {
                Type = type,
                UnreadOnly = unreadOnly,
                Search = search,
                Page = page,
                PageSize = pageSize
            };
            return Json(await api.GetMyNotificationsAsync(session!.AccessToken, query, cancellationToken));
        }
        catch (DriverApiException error)
        {
            return StatusCode((int)error.StatusCode, new { message = error.SafeMessage });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "Không kết nối được máy chủ. Hãy thử tải lại." });
        }
    }

    [HttpGet("notifications/unread-count")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> NotificationUnreadCount(CancellationToken cancellationToken)
    {
        if (!TrySession(out var session))
        {
            return Unauthorized();
        }

        try
        {
            return Json(await api.GetMyNotificationUnreadCountAsync(session!.AccessToken, cancellationToken));
        }
        catch (DriverApiException error)
        {
            return StatusCode((int)error.StatusCode, new { message = error.SafeMessage });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "Không kết nối được máy chủ. Hãy thử tải lại." });
        }
    }

    [HttpPost("notifications/{id:long:min(1)}/read")]
    [ValidateAntiForgeryToken]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> MarkNotificationRead(long id, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session))
        {
            return Unauthorized();
        }

        try
        {
            return Json(await api.MarkMyNotificationReadAsync(session!.AccessToken, id, cancellationToken));
        }
        catch (DriverApiException error)
        {
            return StatusCode((int)error.StatusCode, new { message = error.SafeMessage });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "Mất kết nối với máy chủ. Chưa rõ kết quả đánh dấu đã đọc." });
        }
    }

    [HttpPost("notifications/read-all")]
    [ValidateAntiForgeryToken]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> MarkAllNotificationsRead(CancellationToken cancellationToken)
    {
        if (!TrySession(out var session))
        {
            return Unauthorized();
        }

        try
        {
            return Json(await api.MarkAllMyNotificationsReadAsync(session!.AccessToken, cancellationToken));
        }
        catch (DriverApiException error)
        {
            return StatusCode((int)error.StatusCode, new { message = error.SafeMessage });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "Mất kết nối với máy chủ. Chưa rõ kết quả đánh dấu đọc tất cả." });
        }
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
                    request.AccuracyMeters, request.IsSimulated, request.CapturedAt, request.SampleId, request.JourneyBasis), cancellationToken);
            return Json(new { recordedAt = update.RecordedAt, isSimulated = update.IsSimulated });
        }
        catch (DriverApiException error) { return StatusCode((int)error.StatusCode, new { message = error.SafeMessage }); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or OperationCanceledException)
        { return StatusCode(503, new { message = "Mất kết nối với máy chủ. Vị trí chưa được xác nhận." }); }
    }

    private bool TrySession(out DriverSession? session) =>
        sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out session) &&
        session is { MustChangePassword: false };
}

public sealed record DriverGpsLocationRequest(long TripId, decimal Latitude, decimal Longitude, decimal? AccuracyMeters,
    DateTimeOffset? CapturedAt = null, Guid? SampleId = null, bool IsSimulated = false, string? JourneyBasis = null);
