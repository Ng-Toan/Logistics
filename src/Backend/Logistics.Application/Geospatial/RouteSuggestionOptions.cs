namespace Logistics.Application.Geospatial;

public sealed class RouteSuggestionOptions
{
    public const string SectionName = "Geo:Suggestion";
    public int MaxStops { get; init; } = 50;
    // Verified current OSRM Table capacity; use a lower value for a smaller provider.
    public int TableMaxStops { get; init; } = 100;
    public int TableTimeoutSeconds { get; init; } = 10;
    public int DeadlineSeconds { get; init; } = 45;
    public int SolverMilliseconds { get; init; } = 250;
    public int EffectiveMaxStops => Math.Min(MaxStops, TableMaxStops);
}
