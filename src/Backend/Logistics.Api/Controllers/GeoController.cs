using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Logistics.Infrastructure.Geospatial;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/geo")]
public sealed class GeoController(GeoApplicationService service, GeocodingDiagnostics? diagnostics = null, RouteSuggestionService? suggestion = null) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("geocode")]
    public async Task<GeocodeResponse> Geocode(GeocodeRequest request, CancellationToken cancellationToken)
    {
        var result = await service.GeocodeAsync(request, cancellationToken);
        if (diagnostics?.Last is not null) Response.Headers["Server-Timing"] = diagnostics.ServerTiming;
        return result;
    }

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("service-area/validate")]
    public ServiceAreaResponse Validate(CoordinateDto request) => service.Validate(request);

    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("reverse")]
    public Task<GeocodeResponse> Reverse(CoordinateDto request, CancellationToken cancellationToken) =>
        service.ReverseAsync(request, cancellationToken);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("routes")]
    public Task<RouteResponse> Calculate(RouteRequest request, CancellationToken cancellationToken) =>
        service.CalculateAsync(request, cancellationToken);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("company-depot")]
    [HttpPost("company-depot")]
    public RouteOriginDto CompanyDepot() => suggestion!.CompanyDepot;

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("routes/suggest")]
    public Task<Logistics.Contracts.Geospatial.RouteSuggestionResponse> Suggest(RouteSuggestionRequest request, CancellationToken cancellationToken) =>
        suggestion!.SuggestAsync(request, cancellationToken);
}
