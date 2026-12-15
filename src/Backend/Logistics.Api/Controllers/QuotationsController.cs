using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Contracts.Quotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/quotations")]
public sealed class QuotationsController(IQuotationReadService service, IQuotationDraftService drafts,
    IQuotationCommandRunner commands, IQuotationDispatchService dispatch) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}/revision-context")]
    public async Task<ActionResult<QuotationRevisionContext>> RevisionContext(long id,
        [FromServices] IQuotationRevisionService revisions, CancellationToken ct)
        => Ok(await revisions.ContextAsync(id, ct));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/revisions")]
    public async Task<ActionResult<QuotationDetailResponse>> Revise(long id, CreateQuotationRevisionRequest input,
        [FromServices] IQuotationRevisionService revisions, CancellationToken ct)
    {
        ValidateMoney(input);
        RequireRoutePricing(input);
        var actor = Actor();
        return Ok(await commands.RunAsync(actor, "POST", $"/api/quotations/{id}/revisions", Key(), input,
            _ => revisions.CreateAsync(id, actor, input, ct), ct));
    }
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("eligible-requests")]
    public async Task<ActionResult<QuotationEligibleRequestPage>> Eligible([FromQuery] string? search, [FromQuery] int page = 1,
        CancellationToken ct = default) => Ok(await service.GetEligibleRequestsAsync(search, page, ct));
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet]
    public async Task<ActionResult<QuotationPageResponse>> GetList([FromQuery] QuotationListQuery query, CancellationToken cancellationToken)
        => Ok(await service.GetPageAsync(query, cancellationToken));
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<QuotationDetailResponse>> GetById(long id, CancellationToken cancellationToken)
        => Ok(await service.GetByIdAsync(id, cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPut("{id:long:min(1)}")]
    public async Task<ActionResult<QuotationDetailResponse>> Update(long id, UpdateQuotationDraftRequest input, CancellationToken ct)
    {
        ValidateMoney(input);
        return Ok(await commands.RunAsync(Actor(), "PUT", $"/api/quotations/{id}", Key(), input,
            _ => drafts.UpdateAsync(id, input, ct), ct));
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost]
    public async Task<ActionResult<QuotationDetailResponse>> Create(CreateQuotationDraftRequest input, CancellationToken ct)
    {
        ValidateMoney(input);
        RequireRoutePricing(input);
        var result = await commands.RunAsync(Actor(), "POST", "/api/quotations", Key(), input,
            _ => drafts.CreateAsync(input, ct), ct);
        return CreatedAtAction(nameof(GetById), new { id = result.Quotation.Id }, result);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/send")]
    public async Task<ActionResult<QuotationDispatchResponse>> Send(long id, QuotationDispatchRequest input, CancellationToken ct)
        => Ok(await dispatch.DispatchAsync(Actor(), id, Key(), input, false, ct));
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/resend")]
    public async Task<ActionResult<QuotationDispatchResponse>> Resend(long id, QuotationDispatchRequest input, CancellationToken ct)
        => Ok(await dispatch.DispatchAsync(Actor(), id, Key(), input, true, ct));
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}/delivery")]
    public async Task<ActionResult<QuotationDeliveryResponse>> Delivery(long id, CancellationToken ct)
        => Ok(await dispatch.DeliveryAsync(id, ct));

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{id:long:min(1)}/internal-review/submit")]
    public Task<QuotationDetailResponse> SubmitReview(long id, InternalReviewVersionRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
        => commands.RunAsync(Actor(), "POST", $"/api/quotations/{id}/internal-review/submit", Key(), input,
            _ => reviews.ReviewQuotationAsync(id, input.RowVersion, InternalReviewAction.Submit, null, ct), ct);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/internal-review/approve")]
    public Task<QuotationDetailResponse> ApproveReview(long id, InternalReviewVersionRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
        => commands.RunAsync(Actor(), "POST", $"/api/quotations/{id}/internal-review/approve", Key(), input,
            _ => reviews.ReviewQuotationAsync(id, input.RowVersion, InternalReviewAction.Approve, null, ct), ct);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/internal-review/return")]
    public Task<QuotationDetailResponse> ReturnReview(long id, ReturnInternalReviewRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
    {
        if (QuotationReviewValidation.ReasonError(input.Reason) is { } error)
            throw new Logistics.Application.Common.Exceptions.ValidationException(
                new Dictionary<string, string[]> { [nameof(input.Reason)] = [error] });
        return commands.RunAsync(Actor(), "POST", $"/api/quotations/{id}/internal-review/return", Key(), input,
            _ => reviews.ReviewQuotationAsync(id, input.RowVersion, InternalReviewAction.Return, input.Reason.Trim(), ct), ct);
    }

    private string Key() => Request.Headers["Idempotency-Key"].ToString();
    private long Actor()
    {
        var value = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return long.TryParse(value, out var id) && id > 0 ? id : throw new UnauthorizedAccessException();
    }
    private static void RequireRoutePricing(QuotationDraftInput input)
    {
        if (!input.UseRoutePricing)
            throw new Logistics.Application.Common.Exceptions.BadRequestException("Báo giá mới phải dùng bảng giá theo tuyến. Hãy chọn nhóm xe và tính cước.");
    }

    private static void ValidateMoney(QuotationDraftInput input)
    {
        var result = QuotationAmountCalculator.Calculate(input);
        if (result.Errors.Count != 0) throw new Logistics.Application.Common.Exceptions.ValidationException(result.Errors);
    }
}
