using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/transport-requests")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class TransportRequestsController(
    ITransportRequestReadService readService,
    ITransportRequestWriteService writeService,
    IRequestLocationConfirmationService locationConfirmation)
    : ControllerBase
{
    [HttpPost("{id:long:min(1)}/submit")]
    public async Task<ActionResult<TransportRequestDetailResponse>> Submit(long id,
        SubmitTransportRequestRequest request, CancellationToken cancellationToken)
        => Ok(await writeService.SubmitAsync(id, request, cancellationToken));
    [HttpPost("location-confirmations")]
    public ActionResult<RequestLocationConfirmationResponse> ConfirmLocation(ConfirmRequestLocationRequest request)
        => Ok(locationConfirmation.Confirm(request));
    [HttpGet]
    public async Task<
        ActionResult<TransportRequestPageResponse>> GetList(
        [FromQuery] TransportRequestListQuery query,
        CancellationToken cancellationToken)
    {
        var requests = await readService.GetPageAsync(query,
            cancellationToken);

        return Ok(requests);
    }

    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<TransportRequestDetailResponse>> GetById(
        long id,
        CancellationToken cancellationToken)
    {
        var request = await readService.GetByIdAsync(
            id,
            cancellationToken);

        return Ok(request);
    }

    [HttpPost]
    public async Task<ActionResult<TransportRequestDetailResponse>> CreateDraft(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken)
    {
        var created = await writeService.CreateDraftAsync(
            request,
            cancellationToken);

        return CreatedAtAction(
            nameof(GetById),
            new { id = created.Request.Id },
            created);
    }
    [HttpPut("{id:long:min(1)}")]
    public async Task<ActionResult<TransportRequestDetailResponse>> UpdateDraft(
    long id,
    UpdateTransportRequestDraftRequest request,
    CancellationToken cancellationToken)
    {
        var updated = await writeService.UpdateDraftAsync(
            id,
            request,
            cancellationToken);

        return Ok(updated);
    }
}
