namespace Logistics.Contracts.Geospatial;

// IDs identify visits in this Map Test session, not database entities.
public sealed record SuggestionStopDto(Guid Id, string Kind, CoordinateDto Coordinate);
public sealed class RouteSuggestionRequest
{
    public List<SuggestionStopDto>? Stops { get; init; }
}
public sealed record StopAreaCheckDto(Guid Id, ServiceAreaResponse Check);
public sealed record RouteSuggestionResponse(
    IReadOnlyList<Guid> OriginalOrder, IReadOnlyList<Guid> ProposedOrder,
    RouteResponse OriginalRoute, RouteResponse ProposedRoute,
    IReadOnlyList<StopAreaCheckDto> OriginalAreaChecks, IReadOnlyList<StopAreaCheckDto> ProposedAreaChecks,
    double DurationDeltaSeconds, double DistanceDeltaMeters, bool IsImproved,
    string Method, int MaxStops, string Message);
