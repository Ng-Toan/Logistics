using System.Security.Claims;
using Logistics.Application.Incidents;
using Logistics.Contracts.Incidents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/incidents")]
[Authorize(Policy = AuthorizationPolicies.AccessTokenOnly)]
public sealed class IncidentsController(IIncidentService incidents) : ControllerBase
{
    private long ActorId => long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : 0;

    [HttpGet]
    public Task<IReadOnlyList<IncidentResponse>> List(CancellationToken cancellationToken)
        => incidents.ListAsync(ActorId, cancellationToken);

    [HttpGet("{id:long:min(1)}")]
    public Task<IncidentResponse> Get(long id, CancellationToken cancellationToken)
        => incidents.GetAsync(ActorId, id, cancellationToken);

    [HttpPost]
    [Authorize(Roles = "Admin,Driver")]
    public Task<IncidentResponse> Create(IncidentCreateRequest request, CancellationToken cancellationToken)
        => incidents.CreateAsync(ActorId, request, cancellationToken);

    [HttpPost("{id:long:min(1)}/updates")]
    [Authorize(Roles = "Admin,Driver")]
    public Task<IncidentResponse> Update(long id, IncidentUpdateRequest request, CancellationToken cancellationToken)
        => incidents.AddUpdateAsync(ActorId, id, request, cancellationToken);

    [HttpPost("{id:long:min(1)}/accept")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<IncidentResponse> Accept(long id, IncidentTransitionRequest request, CancellationToken cancellationToken)
        => incidents.AcceptAsync(ActorId, id, request, cancellationToken);

    [HttpPost("{id:long:min(1)}/resolve")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<IncidentResponse> Resolve(long id, IncidentTransitionRequest request, CancellationToken cancellationToken)
        => incidents.ResolveAsync(ActorId, id, request, cancellationToken);

    [HttpPost("{id:long:min(1)}/attachments")]
    [Authorize(Roles = "Admin,Driver")]
    [RequestSizeLimit(5_100_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 5_100_000)]
    public async Task<IncidentAttachmentResponse> Upload(long id, IFormFile file, CancellationToken cancellationToken)
    {
        if (file.Length is <= 0 or > 5_000_000) throw new Logistics.Application.Common.Exceptions.BadRequestException("Ảnh tối đa 5.000.000 byte.");
        using var stream = new MemoryStream();
        await file.CopyToAsync(stream, cancellationToken);
        return await incidents.UploadAsync(ActorId, id, file.FileName, file.ContentType, stream.ToArray(), cancellationToken);
    }

    [HttpGet("{id:long:min(1)}/attachments/{fileId:long:min(1)}")]
    public async Task<IActionResult> Download(long id, long fileId, CancellationToken cancellationToken)
    {
        var file = await incidents.DownloadAsync(ActorId, id, fileId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Bytes, file.File.ContentType);
    }
}
