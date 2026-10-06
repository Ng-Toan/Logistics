using Logistics.Contracts.Geospatial;
using Logistics.Application.Geospatial;

namespace Logistics.UnitTests.Geospatial;

// Synthetic fixtures only. Production must use provider legs and never distribute totals.
internal static class TestRouteLegs
{
    public static RouteLegDto[] Dto(double meters, double seconds, int points) => Enumerable.Range(0, points - 1)
        .Select(i => new RouteLegDto(i, i + 1, meters / (points - 1), seconds / (points - 1))).ToArray();
    public static RouteLegResult[] Result(double meters, double seconds, int points) => Dto(meters, seconds, points)
        .Select(l => new RouteLegResult(l.DistanceMeters, l.DurationSeconds)).ToArray();
}
