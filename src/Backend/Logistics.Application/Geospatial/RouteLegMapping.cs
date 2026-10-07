using Logistics.Contracts.Geospatial;

namespace Logistics.Application.Geospatial;

public static class RouteLegMapping
{
    public static RouteLegDto[] ValidateAndMap(RouteCalculationResult result, int pointCount)
    {
        if (result.Legs is null || result.Legs.Any(l => l is null)) throw new GeoProviderException(GeoFailure.InvalidResponse);
        var legs = result.Legs.Select((l, i) => new RouteLegDto(i, i + 1, l.DistanceMeters, l.DurationSeconds)).ToArray();
        if (!RouteLegValidation.IsValid(result.DistanceMeters, result.DurationSeconds, legs, pointCount)) throw new GeoProviderException(GeoFailure.InvalidResponse);
        return legs;
    }
}
