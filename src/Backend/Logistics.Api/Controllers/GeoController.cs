using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Logistics.Infrastructure.Geospatial;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/geo")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class GeoController(GeoApplicationService service, GeocodingDiagnostics? diagnostics = null, RouteSuggestionService? suggestion = null) : ControllerBase
{
    [HttpPost("geocode")]
    public async Task<GeocodeResponse> Geocode(GeocodeRequest request, CancellationToken cancellationToken)
    {
        var result = await service.GeocodeAsync(request, cancellationToken);
        if (diagnostics?.Last is not null) Response.Headers["Server-Timing"] = diagnostics.ServerTiming;
        return result;
    }

    [HttpPost("service-area/validate")]
    public ServiceAreaResponse Validate(CoordinateDto request) => service.Validate(request);

    [HttpPost("reverse")]
    public Task<GeocodeResponse> Reverse(CoordinateDto request, CancellationToken cancellationToken) =>
        service.ReverseAsync(request, cancellationToken);

    [HttpPost("routes")]
    public Task<RouteResponse> Calculate(RouteRequest request, CancellationToken cancellationToken) =>
        service.CalculateAsync(request, cancellationToken);

    [HttpPost("routes/suggest")]
    public Task<Logistics.Contracts.Geospatial.RouteSuggestionResponse> Suggest(RouteSuggestionRequest request, CancellationToken cancellationToken) =>
        suggestion!.SuggestAsync(request, cancellationToken);
}
