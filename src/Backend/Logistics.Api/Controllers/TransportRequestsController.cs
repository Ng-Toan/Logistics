using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/transport-requests")]
public sealed class TransportRequestsController(
    ITransportRequestReadService readService,
    ITransportRequestWriteService writeService,
    IRequestLocationConfirmationService locationConfirmation,
    ITransportRequestReviewService reviewService)
    : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}/fast-track-pricing-preview")]
    public async Task<ActionResult<FastTrackPricingPreviewResponse>> FastTrackPricingPreview(
        long id,
        [FromQuery] long? vehicleTypeId,
        [FromServices] Logistics.Infrastructure.Quotations.QuotationPricingService pricingService,
        CancellationToken cancellationToken)
        => Ok(await pricingService.PreviewForFastTrackAsync(id, vehicleTypeId, cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("from-template")]
    public async Task<ActionResult<TransportRequestDetailResponse>> CreateFromTemplate(
        CreateTransportRequestFromTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var idempotencyKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (!request.CommandId.HasValue && string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new Logistics.Application.Common.Exceptions.BadRequestException(
                "Thiếu mã thao tác (CommandId hoặc Idempotency-Key) để tránh tạo trùng đơn nháp.");
        }
        var created = await writeService.CreateFromTemplateAsync(request, cancellationToken, idempotencyKey);
        return CreatedAtAction(nameof(GetById), new { id = created.Request.Id }, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{id:long:min(1)}/clone")]
    public async Task<ActionResult<TransportRequestDetailResponse>> Clone(
        long id,
        CloneTransportRequestRequest request,
        CancellationToken cancellationToken)
    {
        var idempotencyKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (!request.CommandId.HasValue && string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new Logistics.Application.Common.Exceptions.BadRequestException(
                "Thiếu mã thao tác (CommandId hoặc Idempotency-Key) để tránh tạo trùng đơn nháp.");
        }
        var created = await writeService.CloneAsync(id, request, cancellationToken, idempotencyKey);
        return CreatedAtAction(nameof(GetById), new { id = created.Request.Id }, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/approve")]
    public async Task<ActionResult<TransportRequestDetailResponse>> Approve(long id,
        ApproveTransportRequestRequest request, CancellationToken cancellationToken)
        => Ok(await reviewService.ApproveAsync(id, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/reject")]
    public async Task<ActionResult<TransportRequestDetailResponse>> Reject(long id,
        RejectTransportRequestRequest request, CancellationToken cancellationToken)
        => Ok(await reviewService.RejectAsync(id, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("{id:long:min(1)}")]
    public async Task<ActionResult<TransportRequestSoftDeleteResponse>> DeleteDraft(long id,
        [FromQuery] DeleteTransportRequestDraftRequest request, CancellationToken cancellationToken)
        => Ok(await reviewService.DeleteDraftAsync(id, request, ActorId(), cancellationToken));

    private long ActorId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(claim, out var id) && id > 0 ? id
            : throw new UnauthorizedAccessException("Access token không có định danh Admin hợp lệ.");
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{id:long:min(1)}/submit")]
    public async Task<ActionResult<TransportRequestDetailResponse>> Submit(long id,
        SubmitTransportRequestRequest request, CancellationToken cancellationToken)
        => Ok(await writeService.SubmitAsync(id, request, cancellationToken));
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("location-confirmations")]
    public ActionResult<RequestLocationConfirmationResponse> ConfirmLocation(ConfirmRequestLocationRequest request)
        => Ok(locationConfirmation.Confirm(request));
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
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

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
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

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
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
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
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
