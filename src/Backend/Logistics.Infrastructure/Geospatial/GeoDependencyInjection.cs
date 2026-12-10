using Logistics.Application.Geospatial;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Geospatial;

public static class GeoDependencyInjection
{
    public static IServiceCollection AddGeospatial(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GeoOptions>().Bind(configuration.GetSection(GeoOptions.SectionName))
            .Validate(options => options.GeocodingProvider == "Photon" && options.RoutingProvider == "OSRM",
                "This MVP supports Photon and OSRM. Register an alternate implementation in DI before selecting it.")
            .Validate(options => ValidUrl(options.PhotonBaseUrl) && ValidUrl(options.OsrmBaseUrl), "Geo provider URLs must be absolute HTTP(S) URLs without credentials, query or fragment.")
            .Validate(options => options.TimeoutSeconds is > 0 and <= 300 && options.GeocodingLimit is > 0 and <= 50,
                "Geo timeout must be 1..300 seconds and geocoding limit 1..50.")
            .Validate(options => options.GeocodingTimeoutSeconds is null or (> 0 and <= 300),
                "Geocoding timeout must be 1..300 seconds when specified.")
            .ValidateOnStart();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<GeoOptions>>().Value;
            if (options.GeocodingCacheSeconds is < 1 or > 86400 || options.GeocodingCacheEntries is < 1 or > 10000 || options.GeocodingConcurrentQueries is < 1 or > 256)
                throw new InvalidOperationException("Geocoding cache limits are invalid.");
            return new GeocodingCache(TimeProvider.System, options.GeocodingCacheEntries,
                TimeSpan.FromSeconds(options.GeocodingCacheSeconds), options.GeocodingConcurrentQueries);
        });
        services.AddScoped<GeocodingDiagnostics>();
        services.AddOptions<ServiceAreaOptions>().Bind(configuration.GetSection(ServiceAreaOptions.SectionName));
        services.AddHttpClient<IGeocodingService, PhotonGeocodingService>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<GeoOptions>>().Value;
            Configure(client, options.PhotonBaseUrl, options.GeocodingTimeoutSeconds ?? options.TimeoutSeconds);
        }).RemoveAllLoggers(); // Photon URL contains the query: never log it through default HttpClient logging.
        services.AddHttpClient<IReverseGeocodingService, PhotonGeocodingService>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<GeoOptions>>().Value;
            Configure(client, options.PhotonBaseUrl, options.GeocodingTimeoutSeconds ?? options.TimeoutSeconds);
        }).RemoveAllLoggers();
        services.AddHttpClient<IRoutingService, OsrmRoutingService>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<GeoOptions>>().Value;
            Configure(client, options.OsrmBaseUrl, options.TimeoutSeconds);
        });
        services.AddSingleton<IServiceAreaValidator, PolygonServiceAreaValidator>();
        services.AddScoped<GeoApplicationService>();
        services.AddOptions<RouteSuggestionOptions>().Bind(configuration.GetSection(RouteSuggestionOptions.SectionName))
            .Validate(o => o.MaxStops is >= 2 and <= 100 && o.TableMaxStops is >= 2 and <= 100 &&
                o.TableTimeoutSeconds is >= 1 and <= 30 && o.DeadlineSeconds is >= 1 and <= 60 &&
                o.SolverMilliseconds is >= 1 and <= 2000, "Route suggestion limits are invalid.").ValidateOnStart();
        services.AddSingleton(p => p.GetRequiredService<IOptions<RouteSuggestionOptions>>().Value);
        services.AddSingleton<PrecedenceRouteSolver>();
        services.AddHttpClient<IRouteCostMatrixService, OsrmRouteCostMatrixService>((provider, client) =>
        {
            var geo = provider.GetRequiredService<IOptions<GeoOptions>>().Value;
            var suggestion = provider.GetRequiredService<RouteSuggestionOptions>();
            Configure(client, geo.OsrmBaseUrl, suggestion.TableTimeoutSeconds);
        }).RemoveAllLoggers();
        services.AddScoped<RouteSuggestionService>();
        services.AddScoped(p => new CompanyDepotSource(p.GetRequiredService<IOptions<Logistics.Application.Trips.CompanyHandoverOptions>>().Value));
        return services;
    }

    private static bool ValidUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static void Configure(HttpClient client, string baseUrl, int timeout)
    {
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(timeout);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Logistics-Geo-MVP/1.0");
    }
}
