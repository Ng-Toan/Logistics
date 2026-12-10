using System.Security.Claims;
using System.Text.Json;
using Logistics.Contracts.Incidents;
using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
[Route("driver-data/incidents")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class DriverIncidentController(DriverExecutionClient api, DriverSessionStore sessions) : Controller
{
    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct) => Relay(HttpMethod.Get, "", null, ct);

    [HttpPost]
    public Task<IActionResult> Create([FromBody] IncidentCreateRequest request, CancellationToken ct)
        => Relay(HttpMethod.Post, "", request, ct);

    [HttpPost("{id:long:min(1)}/updates")]
    public Task<IActionResult> Update(long id, [FromBody] IncidentUpdateRequest request, CancellationToken ct)
        => Relay(HttpMethod.Post, $"/{id}/updates", request, ct);

    [HttpPost("{id:long:min(1)}/attachments")]
    [RequestSizeLimit(5_100_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 5_100_000)]
    public async Task<IActionResult> Upload(long id, IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length is <= 0 or > 5_000_000 || file.ContentType is not ("image/jpeg" or "image/png"))
            return BadRequest(new { message = "Cần ảnh JPG/PNG hợp lệ, tối đa 5.000.000 byte." });
        using var form = new MultipartFormDataContent();
        var part = new StreamContent(file.OpenReadStream());
        part.Headers.ContentType = new(file.ContentType);
        form.Add(part, "file", file.FileName);
        return await Relay(HttpMethod.Post, $"/{id}/attachments", null, ct, form);
    }

    [HttpGet("{id:long:min(1)}/attachments/{fileId:long:min(1)}")]
    public Task<IActionResult> Download(long id, long fileId, CancellationToken ct)
        => Relay(HttpMethod.Get, $"/{id}/attachments/{fileId}", null, ct, file: true);

    private async Task<IActionResult> Relay(HttpMethod method, string path, object? body, CancellationToken ct, HttpContent? content = null, bool file = false)
    {
        if (!sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out var session) || session is not { MustChangePassword: false })
            return Unauthorized();
        try
        {
            using var response = await api.SendIncidentAsync(session.AccessToken, method, path, body, ct, content);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var message = "Chưa xác nhận được thao tác. Hãy tải lại để kiểm tra.";
                if ((int)response.StatusCode < 500)
                {
                    try
                    {
                        using var json = JsonDocument.Parse(bytes);
                        if (json.RootElement.TryGetProperty("detail", out var detail)) message = detail.GetString() ?? message;
                    }
                    catch (JsonException) { }
                }
                return StatusCode((int)response.StatusCode, new { message });
            }
            if (file)
            {
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                return File(bytes, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
            }
            return Content(System.Text.Encoding.UTF8.GetString(bytes), "application/json");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return StatusCode(503, new { message = "Mất kết nối. Chưa rõ kết quả, hãy kiểm tra lại trước khi gửi tiếp." });
        }
    }
}
