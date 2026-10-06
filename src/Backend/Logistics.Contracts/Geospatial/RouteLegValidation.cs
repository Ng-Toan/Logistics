namespace Logistics.Contracts.Geospatial;

public static class RouteLegValidation
{
    // OSRM JSON metrics are rounded to 0.1 m / 0.1 s independently for legs and route.
    // Worst-case accumulated rounding: 0.05 per leg plus 0.05 for total; no relative tolerance.
    public static double SumTolerance(int legCount) => 0.05 * (legCount + 1) + 0.000001;
    public static bool IsValid(double meters, double seconds, IReadOnlyList<RouteLegDto>? legs, int pointCount)
    {
        if (pointCount < 2 || legs is null || legs.Count != pointCount - 1 || !Valid(meters) || !Valid(seconds)) return false;
        double sumMeters = 0, sumSeconds = 0;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            if (leg is null || leg.FromIndex != i || leg.ToIndex != i + 1 || !Valid(leg.DistanceMeters) || !Valid(leg.DurationSeconds)) return false;
            sumMeters += leg.DistanceMeters; sumSeconds += leg.DurationSeconds;
        }
        var tolerance = SumTolerance(legs.Count);
        return double.IsFinite(sumMeters) && double.IsFinite(sumSeconds) && Math.Abs(sumMeters - meters) <= tolerance && Math.Abs(sumSeconds - seconds) <= tolerance;
    }
    private static bool Valid(double value) => double.IsFinite(value) && value >= 0;
}
