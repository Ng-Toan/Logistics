using System.Security.Claims;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController,Route("api/transport-requests/{id:long:min(1)}/fulfillment")]
public sealed class RequestFulfillmentController(IRequestFulfillmentService service):ControllerBase
{
    [HttpGet,Authorize(Policy=AuthorizationPolicies.AdminOrStaff)]
    public Task<RequestFulfillment> Read(long id,CancellationToken ct)=>service.ReadAsync(id,ct);
    [HttpPost("reconcile"),Authorize(Policy=AuthorizationPolicies.AdminOnly)]
    public Task<RequestFulfillment> Reconcile(long id,ReconcileRequestFulfillment input,CancellationToken ct)
    {
        if(!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier)??User.FindFirstValue("sub"),out var actor)||actor<=0)throw new UnauthorizedAccessException();
        return service.ReconcileAsync(id,input,actor,ct);
    }
}
