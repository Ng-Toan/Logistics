using System.Security.Claims;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/trip-execution")]
[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
public sealed class TripExecutionController(ITripExecutionService service) : ControllerBase
{
    private long Actor => long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : 0;
    [HttpGet] public Task<IReadOnlyList<ExecutionProgress>> List(CancellationToken ct) => service.ListAsync(Actor, ct);
    [HttpGet("history")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public Task<DriverTripHistoryPage> History(
        [FromQuery] string? fromDate,
        [FromQuery] string? toDate,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        DateOnly? parsedFrom = null;
        DateOnly? parsedTo = null;
        if (!string.IsNullOrWhiteSpace(fromDate))
        {
            if (!DateOnly.TryParseExact(fromDate.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var f))
            {
                throw new Logistics.Application.Common.Exceptions.BadRequestException("Ngày bắt đầu phải có định dạng YYYY-MM-DD.");
            }

            parsedFrom = f;
        }

        if (!string.IsNullOrWhiteSpace(toDate))
        {
            if (!DateOnly.TryParseExact(toDate.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t))
            {
                throw new Logistics.Application.Common.Exceptions.BadRequestException("Ngày kết thúc phải có định dạng YYYY-MM-DD.");
            }

            parsedTo = t;
        }

        return service.HistoryAsync(Actor, new DriverTripHistoryQuery(parsedFrom, parsedTo, status, page, pageSize), ct);
    }
    [HttpGet("limits")] public ExecutionLimits Limits() => new();
    [HttpGet("{trip:long:min(1)}")] public Task<ExecutionProgress> Read(long trip, CancellationToken ct) => service.ReadAsync(Actor, trip, ct);
    [HttpGet("{trip:long:min(1)}/gps-journey")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<GpsJourney> GpsJourney(long trip, CancellationToken ct) => service.ReadGpsJourneyAsync(Actor, trip, ct);
    [HttpPost("{trip:long:min(1)}/{operation:regex(^(start|company-arrive|finish|depot-return-start|depot-return-confirm)$)}")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<ExecutionProgress> Command(long trip, string operation, ExecutionCommand input, CancellationToken ct)
        => service.CommandAsync(Actor, trip, operation, null, input, ct);
    [HttpPost("{trip:long:min(1)}/stops/{stop:long:min(1)}/{operation:regex(^(arrive|service)$)}")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<ExecutionProgress> Stop(long trip, long stop, string operation, ExecutionCommand input, CancellationToken ct)
        => service.CommandAsync(Actor, trip, operation, stop, input, ct);
    [HttpPost("{trip:long:min(1)}/stops/{stop:long:min(1)}/result")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<ExecutionProgress> Result(long trip, long stop, StopResultInput input, CancellationToken ct)
        => service.CommandAsync(Actor, trip, "result", stop, input, ct);
    [HttpPost("{trip:long:min(1)}/handover")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    public Task<ExecutionProgress> Handover(long trip, HandoverInput input, CancellationToken ct)
        => service.CommandAsync(Actor, trip, "handover", null, input, ct);
    [HttpPost("{trip:long:min(1)}/{operation:regex(^(admin-company-arrive|admin-handover)$)}")]
    [Authorize(Policy=AuthorizationPolicies.AdminOnly)]
    public Task<ExecutionProgress> AdminHandover(long trip,string operation,AdminHandoverInput input,CancellationToken ct)
        =>service.CommandAsync(Actor,trip,operation,null,input,ct);
    [HttpPost("{trip:long:min(1)}/admin-evidence")]
    [Authorize(Policy=AuthorizationPolicies.AdminOnly)]
    [RequestSizeLimit(5_100_000)] [RequestFormLimits(MultipartBodyLengthLimit=5_100_000)]
    public Task<ExecutionFile> AdminUpload(long trip,IFormFile file,CancellationToken ct)=>Upload(trip,null,file,ct);
    [HttpPost("{trip:long:min(1)}/confirm-handover")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<ExecutionProgress> Confirm(long trip, HandoverInput input, CancellationToken ct)
        => service.CommandAsync(Actor, trip, "confirm-handover", null, input, ct);
    [HttpPost("{trip:long:min(1)}/evidence")]
    [Authorize(Policy = AuthorizationPolicies.DriverOnly)]
    [RequestSizeLimit(5_100_000)] [RequestFormLimits(MultipartBodyLengthLimit = 5_100_000)]
    public async Task<ExecutionFile> Upload(long trip, [FromForm] long? stopId, IFormFile file, CancellationToken ct)
    {
        if (file.Length is <= 0 or > 5_000_000) throw new Logistics.Application.Common.Exceptions.BadRequestException("Ảnh tối đa 5.000.000 byte.");
        using var stream = new MemoryStream(); await file.CopyToAsync(stream, ct);
        return await service.UploadAsync(Actor, trip, stopId, file.FileName, file.ContentType, stream.ToArray(), ct);
    }
    [HttpGet("{trip:long:min(1)}/evidence/{file:long:min(1)}")]
    public async Task<IActionResult> Download(long trip, long file, CancellationToken ct)
    {
        var result = await service.DownloadAsync(Actor, trip, file, ct);
        Response.Headers.CacheControl = "no-store"; Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(result.Bytes, result.File.ContentType, result.File.Name);
    }
}
