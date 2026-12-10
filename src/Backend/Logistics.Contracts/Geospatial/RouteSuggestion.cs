namespace Logistics.Contracts.Geospatial;

// IDs identify visits in this Map Test session, not database entities.
public sealed record SuggestionStopDto(Guid Id, string Kind, CoordinateDto Coordinate);
public sealed class RouteSuggestionRequest
{
    public List<SuggestionStopDto>? Stops { get; init; }
    // Omitted by legacy clients: retain their fixed first service visit.
    public bool UseCompanyDepot { get; init; }
    public RouteOriginDto? Origin { get; init; }
    public bool Optimize { get; init; } = true;
}
public sealed record RouteOriginDto(string Source, string Label, CoordinateDto? Coordinate,
    string? VerificationSource, bool Verified, DateTimeOffset? ReadyAt = null, string? ReadyAtSource = null);
public sealed record OriginLegDto(double DistanceMeters, double DurationSeconds);
public sealed record StopAreaCheckDto(Guid Id, ServiceAreaResponse Check);
public sealed record RouteSuggestionResponse(
    IReadOnlyList<Guid> OriginalOrder, IReadOnlyList<Guid> ProposedOrder,
    RouteResponse OriginalRoute, RouteResponse ProposedRoute,
    IReadOnlyList<StopAreaCheckDto> OriginalAreaChecks, IReadOnlyList<StopAreaCheckDto> ProposedAreaChecks,
    double DurationDeltaSeconds, double DistanceDeltaMeters, bool IsImproved,
    string Method, int MaxStops, string Message)
{
    public RouteOriginDto? Origin { get; init; }
    public string Scope { get; init; } = "ServiceStopsOnly";
    public OriginLegDto? OriginalOriginLeg { get; init; }
    public OriginLegDto? ProposedOriginLeg { get; init; }
    public string? Basis { get; init; }
}
