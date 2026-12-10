using Logistics.Contracts.Geospatial;
using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public static class PlanningOriginCalculator
{
    public static PlanningResult Attach(PlanningResult plan, RouteOriginDto origin, OriginLegDto? leg,
        string optimizationScope = "NotOptimized")
    {
        var valid = origin.Verified && leg is { DurationSeconds: >= 0, DistanceMeters: >= 0 } &&
            double.IsFinite(leg.DurationSeconds) && double.IsFinite(leg.DistanceMeters);
        DateTimeOffset? departure = null;
        try { if (valid) departure = plan.StartAt?.AddSeconds(-leg!.DurationSeconds); }
        catch (ArgumentOutOfRangeException) { valid = false; }
        var outcome = !valid || departure is null || origin.ReadyAt is null || string.IsNullOrWhiteSpace(origin.ReadyAtSource)
            ? "InsufficientData" : origin.ReadyAt > departure ? "Ineligible" : "Calculated";
        return plan with { Origin = new(origin, outcome, valid ? leg : null, departure,
            valid ? "OriginAndServiceStops" : "ServiceStopsOnly", optimizationScope) };
    }
}
