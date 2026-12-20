using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.RegularCustomers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/customers/{customerId:long:min(1)}/order-templates")]
public sealed class CustomerOrderTemplatesController(
    ICustomerOrderTemplateService service) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<OrderTemplateSummaryResponse>>> GetList(
        long customerId,
        [FromQuery] bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var allowInactive = User.IsInRole("Admin") && includeInactive;
        return Ok(await service.GetListAsync(customerId, allowInactive, cancellationToken));
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("{templateId:long:min(1)}")]
    public async Task<ActionResult<OrderTemplateDetailResponse>> GetById(
        long customerId,
        long templateId,
        CancellationToken cancellationToken)
        => Ok(await service.GetByIdAsync(customerId, templateId, User.IsInRole("Admin"), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost]
    public async Task<ActionResult<OrderTemplateDetailResponse>> Create(
        long customerId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var created = await service.CreateAsync(customerId, request, ActorId(), cancellationToken);
        return CreatedAtAction(nameof(GetById), new { customerId, templateId = created.Summary.Id }, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("{templateId:long:min(1)}")]
    public async Task<ActionResult<OrderTemplateDetailResponse>> Update(
        long customerId,
        long templateId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.UpdateAsync(customerId, templateId, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("{templateId:long:min(1)}")]
    public async Task<IActionResult> Deactivate(
        long customerId,
        long templateId,
        [FromQuery, Required, Range(typeof(long), "0", "9223372036854775807")] long? rowVersion,
        CancellationToken cancellationToken)
    {
        await service.DeactivateAsync(customerId, templateId, rowVersion!.Value, ActorId(), cancellationToken);
        return NoContent();
    }

    private long ActorId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(claim, out var id) && id > 0
            ? id
            : throw new UnauthorizedAccessException("Access token không có định danh hợp lệ.");
    }
}
