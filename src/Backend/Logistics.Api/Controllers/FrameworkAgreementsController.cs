using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.RegularCustomers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/framework-agreements")]
public sealed class FrameworkAgreementsController(
    IFrameworkAgreementService service) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<FrameworkAgreementResponse>>> GetList(
        [FromQuery] long? customerId,
        CancellationToken cancellationToken)
        => Ok(await service.GetListAsync(customerId, cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}")]
    public async Task<ActionResult<FrameworkAgreementResponse>> GetById(
        long id,
        CancellationToken cancellationToken)
        => Ok(await service.GetByIdAsync(id, cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("/api/customers/{customerId:long:min(1)}/framework-agreements/active")]
    public async Task<ActionResult<FrameworkAgreementResponse?>> GetActiveForCustomer(
        long customerId,
        CancellationToken cancellationToken)
    {
        var active = await service.GetActiveForCustomerAsync(customerId, cancellationToken);
        return active is null ? NoContent() : Ok(active);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost]
    public async Task<ActionResult<FrameworkAgreementResponse>> Create(
        CreateFrameworkAgreementRequest request,
        CancellationToken cancellationToken)
    {
        var created = await service.CreateAsync(request, ActorId(), cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("{id:long:min(1)}")]
    public async Task<ActionResult<FrameworkAgreementResponse>> Update(
        long id,
        UpdateFrameworkAgreementRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.UpdateAsync(id, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/activate")]
    public async Task<ActionResult<FrameworkAgreementResponse>> Activate(
        long id,
        FrameworkAgreementActionRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.ActivateAsync(id, request.RowVersion!.Value, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/suspend")]
    public async Task<ActionResult<FrameworkAgreementResponse>> Suspend(
        long id,
        FrameworkAgreementReasonRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.SuspendAsync(id, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/resume")]
    public async Task<ActionResult<FrameworkAgreementResponse>> Resume(
        long id,
        FrameworkAgreementActionRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.ResumeAsync(id, request.RowVersion!.Value, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/terminate")]
    public async Task<ActionResult<FrameworkAgreementResponse>> Terminate(
        long id,
        FrameworkAgreementReasonRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.TerminateAsync(id, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/expire")]
    public async Task<ActionResult<FrameworkAgreementResponse>> MarkExpired(
        long id,
        FrameworkAgreementActionRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.MarkExpiredAsync(id, request.RowVersion!.Value, ActorId(), cancellationToken));

    private long ActorId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(claim, out var id) && id > 0
            ? id
            : throw new UnauthorizedAccessException("Access token không có định danh hợp lệ.");
    }
}
