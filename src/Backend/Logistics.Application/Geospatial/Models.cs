using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public sealed record GeocodingResult(string DisplayName, GeoCoordinate Coordinate, string? City, string? Country);

public sealed record RouteCalculationResult(double DistanceMeters, double DurationSeconds, IReadOnlyList<GeoCoordinate> Geometry)
{
    public IReadOnlyList<RouteLegResult>? Legs { get; init; }
}
public sealed record RouteLegResult(double DistanceMeters, double DurationSeconds);

public sealed record ServiceAreaResult(GeoCoordinate Coordinate, bool? IsInServiceArea, string? Warning, string? BoundaryVersion);
