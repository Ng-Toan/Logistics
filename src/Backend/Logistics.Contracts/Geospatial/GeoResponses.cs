namespace Logistics.Contracts.Geospatial;

public sealed record GeocodingCandidateDto(string DisplayName, CoordinateDto Coordinate, string? City, string? Country);
public sealed record GeocodeResponse(IReadOnlyList<GeocodingCandidateDto> Candidates);
public sealed record ServiceAreaResponse(CoordinateDto Coordinate, bool? IsInServiceArea, string? Warning, string? BoundaryVersion);

// GeoJSON coordinate pairs are [longitude, latitude], unlike the named C# coordinate DTO.
public sealed record LineStringDto(string Type, IReadOnlyList<double[]> Coordinates);
public sealed record RouteResponse(
    double DistanceMeters,
    double DurationSeconds,
    LineStringDto Geometry,
    IReadOnlyList<ServiceAreaResponse> ServiceAreaChecks)
{
    public IReadOnlyList<RouteLegDto>? Legs { get; init; }
}
// Zero-based occurrence indexes into the request/order, never distinct coordinates.
public sealed record RouteLegDto(int FromIndex, int ToIndex, double DistanceMeters, double DurationSeconds);
