namespace Logistics.Contracts.Trips;

public sealed record PlanningInput(DateTimeOffset? StartAt = null);
public sealed record ApplyTripPlanInput(long RowVersion, string Basis, DateTimeOffset StartAt);
public sealed record PlanningIssue(string Code, string Message);
public sealed record EvaluationResource(string Kind, long Id, string Code, string? Status = null);
public sealed record EvaluationValue(string Name, decimal? Actual, decimal? Limit, string Unit);
public sealed record DriverCondition(string Code, string Outcome, string Message,
    string Guidance, IReadOnlyList<EvaluationValue> Values, IReadOnlyList<EvaluationResource> Resources,
    DateTimeOffset? RequiredStartAt = null, DateTimeOffset? RequiredEndAt = null,
    DateTimeOffset? ReferenceStartAt = null, DateTimeOffset? ReferenceEndAt = null, string? ReferenceType = null);
public static class DriverEvaluation
{
    public static string Aggregate(IReadOnlyList<DriverCondition> conditions) => conditions.Count == 0
        || conditions.Any(c => c.Outcome is not ("Passed" or "Failed" or "InsufficientData")) ? "InsufficientData"
        : conditions.Any(c => c.Outcome == "Failed") ? "Ineligible"
        : conditions.Any(c => c.Outcome == "InsufficientData") ? "InsufficientData" : "Eligible";
}
public sealed record PlannedStop(long StopId, string Kind, decimal WeightKg, double HandlingSeconds,
    DateTimeOffset? ArrivalAt, DateTimeOffset? HandlingStartAt, DateTimeOffset? DepartureAt);
public sealed record PlannedLeg(long FromStopId, long ToStopId, double DistanceMeters, double DurationSeconds);
public sealed record PlanningResult(string Outcome, string Basis, IReadOnlyList<PlanningIssue> Issues,
    IReadOnlyList<PlannedStop> Stops, IReadOnlyList<PlannedLeg> Legs, string? RouteSource,
    double? TravelSeconds, double? HandlingSeconds, double BufferSeconds,
    DateTimeOffset? StartAt, DateTimeOffset? CompletionAt, DateTimeOffset? OccupiedUntil,
    DateTimeOffset? DesiredDeliveryAt, double? DeliveryDifferenceSeconds);
public sealed record DriverPlanningResult(long DriverId, string DriverCode, string Name,
    long? VehicleTypeId, string? VehicleTypeName, string Outcome, IReadOnlyList<PlanningIssue> Issues,
    long? CoveringShiftId, IReadOnlyList<ConnectionCheck> Connections,
    DateTimeOffset? CoveringShiftStartAt = null, DateTimeOffset? CoveringShiftEndAt = null,
    string? CoveringShiftType = null, IReadOnlyList<DriverCondition>? Conditions = null);
public sealed record ConnectionCheck(long TripId, string Direction, double? TravelSeconds, double? AvailableSeconds,
    string? TimeBasis = null, DateTimeOffset? DepartureAt = null, long? FromTripStopId = null,
    decimal? FromLatitude = null, decimal? FromLongitude = null,
    string? TripCode = null, string? TripStatus = null, string? Outcome = null,
    DateTimeOffset? ArrivalAt = null, double? ShortfallSeconds = null,
    decimal? ToLatitude = null, decimal? ToLongitude = null);
public sealed record TripAssignmentHistory(long AssignmentId, long DriverId, string DriverName,
    DateTimeOffset AssignedAt, bool IsCurrent);
public sealed record TripPlanningReadResponse(long RowVersion, PlanningResult? Plan, bool IsCurrent,
    IReadOnlyList<PlanningIssue> Issues);
