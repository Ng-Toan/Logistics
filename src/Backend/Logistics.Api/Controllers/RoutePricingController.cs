using System.Security.Claims;
using Logistics.Contracts.Quotations;
using Logistics.Infrastructure.Quotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/route-pricing")]
[Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
public sealed class RoutePricingController(QuotationPricingService pricing) : ControllerBase
{
    [HttpGet("handling-tariffs")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<IReadOnlyList<HandlingTariffResponse>> HandlingTariffs([FromServices] Logistics.Infrastructure.Persistence.LogisticsDbContext db, [FromServices] TimeProvider clock, CancellationToken ct) => new HandlingPricingService(db,clock).ListAsync(ct);

    [HttpPost("handling-tariffs")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<HandlingTariffResponse> AddHandlingTariff(HandlingTariffInput input, [FromServices] Logistics.Infrastructure.Persistence.LogisticsDbContext db, [FromServices] TimeProvider clock, CancellationToken ct) =>
        new HandlingPricingService(db,clock).AddAsync(input,long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? throw new UnauthorizedAccessException()),ct);

    [HttpGet("vehicles")]
    public Task<IReadOnlyList<RoutePricingVehicle>> Vehicles(CancellationToken ct) => pricing.VehiclesAsync(ct);

    [HttpGet("preview")]
    public Task<QuotationRoutePreview> Preview(long requestId, long vehicleTypeId, CancellationToken ct) =>
        pricing.PreviewAsync(requestId, vehicleTypeId, ct);

    [HttpGet("tariffs")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<IReadOnlyList<RouteTariffResponse>> Tariffs(CancellationToken ct) => pricing.ListAsync(ct);

    [HttpPost("tariffs")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public Task<RouteTariffResponse> AddTariff(RouteTariffInput input, CancellationToken ct) =>
        pricing.AddAsync(input, long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ??
            User.FindFirstValue("sub") ?? throw new UnauthorizedAccessException()), ct);
}
