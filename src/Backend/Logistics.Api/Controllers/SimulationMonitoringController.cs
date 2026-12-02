using System.Security.Claims;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
namespace Logistics.Api.Controllers;
[ApiController, Route("api/simulation-monitoring"), Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class SimulationMonitoringController(ISimulationMonitoringService service) : ControllerBase
{
    private long Actor => long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : 0;
    [HttpGet("capability")] public Task<SimulationCapability> Capability(CancellationToken ct) => service.CapabilityAsync(Actor, ct);
    [HttpGet] public Task<SimulationSnapshot> Snapshot(CancellationToken ct) => service.SnapshotAsync(Actor, ct);
    [HttpGet("drivers/{driver:long:min(1)}")] public Task<SimulationDetail> Detail(long driver, CancellationToken ct) => service.DetailAsync(Actor, driver, ct);
    [HttpGet("drivers/{driver:long:min(1)}/trips/{trip:long:min(1)}/evidence/{file:long:min(1)}")]
    public async Task<IActionResult> Evidence(long driver, long trip, long file, CancellationToken ct)
    { var result = await service.EvidenceAsync(Actor, driver, trip, file, ct); Response.Headers["X-Content-Type-Options"]="nosniff"; return File(result.Bytes,result.File.ContentType,result.File.Name); }
}
