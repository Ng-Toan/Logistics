using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public interface IGeocodingService
{
    Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken cancellationToken);
}

public interface IRoutingService
{
    Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken cancellationToken);
}

public interface IServiceAreaValidator
{
    ServiceAreaResult Validate(GeoCoordinate coordinate);
}
