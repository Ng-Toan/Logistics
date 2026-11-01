using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/quotations")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class QuotationsController(IQuotationReadService service, IQuotationDraftService drafts,
    IQuotationCommandRunner commands, IQuotationDispatchService dispatch) : ControllerBase
{
    [HttpGet("{id:long:min(1)}/revision-context")]
    public async Task<ActionResult<QuotationRevisionContext>> RevisionContext(long id,
        [FromServices] IQuotationRevisionService revisions, CancellationToken ct)
        => Ok(await revisions.ContextAsync(id, ct));

    [HttpPost("{id:long:min(1)}/revisions")]
    public async Task<ActionResult<QuotationDetailResponse>> Revise(long id, CreateQuotationRevisionRequest input,
        [FromServices] IQuotationRevisionService revisions, CancellationToken ct)
    {
        ValidateMoney(input);
        var actor = Actor();
        return Ok(await commands.RunAsync(actor, "POST", $"/api/quotations/{id}/revisions", Key(), input,
            _ => revisions.CreateAsync(id, actor, input, ct), ct));
    }
    [HttpGet("eligible-requests")]
    public async Task<ActionResult<QuotationEligibleRequestPage>> Eligible([FromQuery] string? search, [FromQuery] int page = 1,
        CancellationToken ct = default) => Ok(await service.GetEligibleRequestsAsync(search, page, ct));
    [HttpGet]
    public async Task<ActionResult<QuotationPageResponse>> GetList([FromQuery] QuotationListQuery query, CancellationToken cancellationToken)
        => Ok(await service.GetPageAsync(query, cancellationToken));
    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<QuotationDetailResponse>> GetById(long id, CancellationToken cancellationToken)
        => Ok(await service.GetByIdAsync(id, cancellationToken));

    [HttpPut("{id:long:min(1)}")]
    public async Task<ActionResult<QuotationDetailResponse>> Update(long id, UpdateQuotationDraftRequest input, CancellationToken ct)
    {
        ValidateMoney(input);
        return Ok(await commands.RunAsync(Actor(), "PUT", $"/api/quotations/{id}", Key(), input,
            _ => drafts.UpdateAsync(id, input, ct), ct));
    }

    [HttpPost]
    public async Task<ActionResult<QuotationDetailResponse>> Create(CreateQuotationDraftRequest input, CancellationToken ct)
    {
        ValidateMoney(input);
        var result = await commands.RunAsync(Actor(), "POST", "/api/quotations", Key(), input,
            _ => drafts.CreateAsync(input, ct), ct);
        return CreatedAtAction(nameof(GetById), new { id = result.Quotation.Id }, result);
    }

    [HttpPost("{id:long:min(1)}/send")]
    public async Task<ActionResult<QuotationDispatchResponse>> Send(long id, QuotationDispatchRequest input, CancellationToken ct)
        => Ok(await dispatch.DispatchAsync(Actor(), id, Key(), input, false, ct));
    [HttpPost("{id:long:min(1)}/resend")]
    public async Task<ActionResult<QuotationDispatchResponse>> Resend(long id, QuotationDispatchRequest input, CancellationToken ct)
        => Ok(await dispatch.DispatchAsync(Actor(), id, Key(), input, true, ct));
    [HttpGet("{id:long:min(1)}/delivery")]
    public async Task<ActionResult<QuotationDeliveryResponse>> Delivery(long id, CancellationToken ct)
        => Ok(await dispatch.DeliveryAsync(id, ct));

    private string Key() => Request.Headers["Idempotency-Key"].ToString();
    private long Actor()
    {
        var value = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return long.TryParse(value, out var id) && id > 0 ? id : throw new UnauthorizedAccessException();
    }
    private static void ValidateMoney(QuotationDraftInput input)
    {
        var result = QuotationAmountCalculator.Calculate(input);
        if (result.Errors.Count != 0) throw new Logistics.Application.Common.Exceptions.ValidationException(result.Errors);
    }
}
