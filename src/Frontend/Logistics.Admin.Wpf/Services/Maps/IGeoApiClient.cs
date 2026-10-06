using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Services.Maps;

public interface IGeoApiClient
{
    Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken cancellationToken);
    Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto coordinate, CancellationToken cancellationToken);
    Task<RouteResponse> CalculateRouteAsync(RouteRequest request, CancellationToken cancellationToken);
}
