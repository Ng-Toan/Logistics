using System.Security.Claims;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
namespace Logistics.Api.Controllers;
[ApiController,Authorize(Policy=AuthorizationPolicies.AdminOnly),Route("api/trip-operations")]
public sealed class TripOperationsController(ITripOperationsService service):ControllerBase
{
    private long Actor=>long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier)??User.FindFirstValue("sub"),out var id)&&id>0?id:throw new UnauthorizedAccessException();
    [HttpGet("redeliveries")] public Task<IReadOnlyList<RedeliveryRecord>> Records(CancellationToken ct)=>service.RecordsAsync(ct);
    [HttpGet("{id:long}/failure-check")] public Task<TripFailureCheck> FailureCheck(long id,CancellationToken ct)=>service.FailureCheckAsync(id,ct);
    [HttpPost("{id:long}/fail")] public Task<TripFailureCheck> Fail(long id,FailTripCommand input,CancellationToken ct)=>service.FailAsync(id,input,Actor,ct);
    [HttpGet("{id:long}/check")] public Task<TripCompletionCheck> Check(long id,CancellationToken ct)=>service.CheckAsync(id,ct);
    [HttpPost("{id:long}/complete")] public Task<TripCompletionCheck> Complete(long id,ExecutionCommand input,CancellationToken ct)=>service.CompleteAsync(id,input,Actor,ct);
    [HttpGet("warehouse-sources")] public Task<IReadOnlyList<WarehouseSource>> Sources(CancellationToken ct)=>service.SourcesAsync(ct);
    [HttpPost("warehouse-sources/{item:long}/measure")] public async Task<IActionResult> Measure(long item,WarehouseWeightMeasurement input,CancellationToken ct){await service.MeasureAsync(item,input,Actor,ct);return Ok(new{saved=true});}
    [HttpGet("redeliveries/{id:long}")] public Task<RedeliverySaved> Read(long id,CancellationToken ct)=>service.ReadAsync(id,ct);
    [HttpPost("redeliveries")] public Task<RedeliverySaved> Create(CreateRedelivery input,CancellationToken ct)=>service.CreateAsync(input,Actor,ct);
    [HttpPost("redeliveries/{id:long}/ready")] public Task<RedeliverySaved> Ready(long id,RedeliveryAction input,CancellationToken ct)=>service.ReadyAsync(id,input,Actor,ct);
    [HttpPut("redeliveries/{id:long}")] public Task<RedeliverySaved> Resize(long id,ResizeRedelivery input,CancellationToken ct)=>service.ResizeAsync(id,input,Actor,ct);
    [HttpPost("redeliveries/{id:long}/cancel")] public Task<RedeliverySaved> Cancel(long id,RedeliveryAction input,CancellationToken ct)=>service.CancelAsync(id,input,Actor,ct);
}
