namespace Logistics.Infrastructure.Geospatial;

public sealed class GeoOptions
{
    public const string SectionName = "Geo";
    public string GeocodingProvider { get; init; } = "Photon";
    public string RoutingProvider { get; init; } = "OSRM";
    public string PhotonBaseUrl { get; init; } = "https://photon.komoot.io/";
    public string OsrmBaseUrl { get; init; } = "http://127.0.0.1:5001/";
    public int TimeoutSeconds { get; init; } = 15;
    public int? GeocodingTimeoutSeconds { get; init; }
    public int GeocodingLimit { get; init; } = 10;
    public int GeocodingCacheSeconds { get; init; } = 300;
    public int GeocodingCacheEntries { get; init; } = 256;
    public int GeocodingConcurrentQueries { get; init; } = 16;
}

public sealed class ServiceAreaOptions
{
    public const string SectionName = "Geo:ServiceArea";
    public string? BoundaryPath { get; init; }
    public string? Source { get; init; }
    public string? License { get; init; }
    public string? Version { get; init; }
    public string? Sha256 { get; init; }
}
