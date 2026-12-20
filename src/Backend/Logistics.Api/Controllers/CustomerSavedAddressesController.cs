using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/customers/{customerId:long:min(1)}/saved-addresses")]
public sealed class CustomerSavedAddressesController(
    ICustomerSavedAddressService service) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SavedAddressResponse>>> GetList(
        long customerId,
        [FromQuery] bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var allowInactive = User.IsInRole("Admin") && includeInactive;
        return Ok(await service.GetListAsync(customerId, allowInactive, cancellationToken));
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost]
    public async Task<ActionResult<SavedAddressResponse>> Create(
        long customerId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken)
    {
        var created = await service.CreateAsync(customerId, request, ActorId(), cancellationToken);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("{addressId:long:min(1)}")]
    public async Task<ActionResult<SavedAddressResponse>> Update(
        long customerId,
        long addressId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.UpdateAsync(customerId, addressId, request, ActorId(), cancellationToken));

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("{addressId:long:min(1)}")]
    public async Task<IActionResult> Deactivate(
        long customerId,
        long addressId,
        [FromQuery, Required, Range(typeof(long), "0", "9223372036854775807")] long? rowVersion,
        CancellationToken cancellationToken)
    {
        await service.DeactivateAsync(customerId, addressId, rowVersion!.Value, ActorId(), cancellationToken);
        return NoContent();
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{addressId:long:min(1)}/location-confirmation")]
    public async Task<ActionResult<RequestLocationConfirmationResponse>> IssueLocationConfirmation(
        long customerId,
        long addressId,
        SavedAddressLocationConfirmationRequest request,
        CancellationToken cancellationToken)
        => Ok(await service.IssueLocationConfirmationAsync(customerId, addressId, request.ClientKey, cancellationToken));

    private long ActorId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return long.TryParse(claim, out var id) && id > 0
            ? id
            : throw new UnauthorizedAccessException("Access token không có định danh hợp lệ.");
    }
}
