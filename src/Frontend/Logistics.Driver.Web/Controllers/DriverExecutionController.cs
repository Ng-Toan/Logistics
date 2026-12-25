using System.Security.Claims;
using Logistics.Contracts.Trips;
using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
[Route("driver-data/execution")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class DriverExecutionController(DriverExecutionClient api, DriverSessionStore sessions) : Controller
{
    private async Task<IActionResult> Relay(HttpMethod method, string path, object? body, CancellationToken ct, HttpContent? content = null, bool file = false)
    {
        if (!sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out var session) || session is not { MustChangePassword: false }) return Unauthorized();
        try
        {
            using var response = await api.SendAsync(session.AccessToken, method, path, body, content, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                string message = "Hệ thống chưa xác nhận thao tác. Tải lại tiến trình trước khi thử tiếp.";
                if ((int)response.StatusCode < 500)
                {
                    try { using var json = System.Text.Json.JsonDocument.Parse(bytes); if (json.RootElement.TryGetProperty("detail", out var detail)) message = detail.GetString() ?? message; }
                    catch (System.Text.Json.JsonException) { }
                }
                return StatusCode((int)response.StatusCode, new { message });
            }
            if (file) { Response.Headers["X-Content-Type-Options"] = "nosniff"; return File(bytes, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream"); }
            return Content(System.Text.Encoding.UTF8.GetString(bytes), "application/json");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        { return StatusCode(503, new { message = "Mất kết nối hoặc quá thời gian. Chưa rõ kết quả; tải lại tiến trình để đối chiếu." }); }
    }
    [HttpGet] public Task<IActionResult> List(CancellationToken ct) => Relay(HttpMethod.Get, "", null, ct);
    [HttpGet("history")]
    public Task<IActionResult> History(
        [FromQuery] string? fromDate,
        [FromQuery] string? toDate,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var parts = new List<string>
        {
            $"page={page}",
            $"pageSize={pageSize}"
        };
        if (!string.IsNullOrWhiteSpace(fromDate))
        {
            parts.Add($"fromDate={Uri.EscapeDataString(fromDate.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(toDate))
        {
            parts.Add($"toDate={Uri.EscapeDataString(toDate.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            parts.Add($"status={Uri.EscapeDataString(status.Trim())}");
        }

        return Relay(HttpMethod.Get, $"/history?{string.Join("&", parts)}", null, ct);
    }
    [HttpGet("limits")] public Task<IActionResult> Limits(CancellationToken ct) => Relay(HttpMethod.Get, "/limits", null, ct);
    [HttpGet("{trip:long:min(1)}")] public Task<IActionResult> Read(long trip, CancellationToken ct) => Relay(HttpMethod.Get, $"/{trip}", null, ct);
    [HttpGet("{trip:long:min(1)}/gps-journey")]
    public Task<IActionResult> GpsJourney(long trip, CancellationToken ct) => Relay(HttpMethod.Get, $"/{trip}/gps-journey", null, ct);
    [HttpPost("{trip:long:min(1)}/{operation:regex(^(start|company-arrive|finish|depot-return-start|depot-return-confirm)$)}")]
    public Task<IActionResult> Command(long trip, string operation, [FromBody] ExecutionCommand input, CancellationToken ct) => Relay(HttpMethod.Post, $"/{trip}/{operation}", input, ct);
    [HttpPost("{trip:long:min(1)}/stops/{stop:long:min(1)}/{operation:regex(^(arrive|service)$)}")]
    public Task<IActionResult> Stop(long trip, long stop, string operation, [FromBody] ExecutionCommand input, CancellationToken ct) => Relay(HttpMethod.Post, $"/{trip}/stops/{stop}/{operation}", input, ct);
    [HttpPost("{trip:long:min(1)}/stops/{stop:long:min(1)}/result")]
    public Task<IActionResult> Result(long trip, long stop, [FromBody] StopResultInput input, CancellationToken ct) => Relay(HttpMethod.Post, $"/{trip}/stops/{stop}/result", input, ct);
    [HttpPost("{trip:long:min(1)}/handover")]
    public Task<IActionResult> Handover(long trip, [FromBody] HandoverInput input, CancellationToken ct) => Relay(HttpMethod.Post, $"/{trip}/handover", input, ct);
    [HttpPost("{trip:long:min(1)}/evidence")]
    [RequestSizeLimit(5_100_000)] [RequestFormLimits(MultipartBodyLengthLimit = 5_100_000)]
    public async Task<IActionResult> Upload(long trip, long? stopId, IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length is <= 0 or > 5_000_000 || file.ContentType is not ("image/jpeg" or "image/png")
            || string.IsNullOrWhiteSpace(file.FileName) || file.FileName.Any(char.IsControl))
            return BadRequest(new { message = "Cần ảnh JPG/PNG hợp lệ, tối đa 5.000.000 byte." });
        using var form = new MultipartFormDataContent();
        var part = new StreamContent(file.OpenReadStream()); part.Headers.ContentType = new(file.ContentType);
        form.Add(part, "file", file.FileName);
        if (stopId is { } stop) form.Add(new StringContent(stop.ToString(System.Globalization.CultureInfo.InvariantCulture)), "stopId");
        return await Relay(HttpMethod.Post, $"/{trip}/evidence", null, ct, form);
    }
    [HttpGet("{trip:long:min(1)}/evidence/{file:long:min(1)}")]
    public Task<IActionResult> Download(long trip, long file, CancellationToken ct) => Relay(HttpMethod.Get, $"/{trip}/evidence/{file}", null, ct, file: true);
}
