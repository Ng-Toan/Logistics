using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Geospatial;

public sealed class PhotonGeocodingService(HttpClient client, IOptions<GeoOptions> options,
    GeocodingCache? cache = null, GeocodingDiagnostics? diagnostics = null) : IGeocodingService
{
    public async Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 1000) throw new BadRequestException("Địa chỉ không hợp lệ.");
        // No bbox or city filter: candidates outside the service area remain selectable.
        var normalized = GeocodingCache.Normalize(address);
        var path = $"api/?q={Uri.EscapeDataString(normalized)}&limit={options.Value.GeocodingLimit}";
        async Task<GeocodingFetch> Fetch(CancellationToken token)
        {
            double elapsed = 0;
            var results = await ProviderHttp.ReadAsync<IReadOnlyList<GeocodingResult>>(client, path, false, Map, token,
                duration => elapsed = duration).ConfigureAwait(false);
            return new(results, elapsed);
        }
        GeocodingCacheResult result;
        if (cache is not null) result = await cache.GetAsync(new(normalized, client.BaseAddress!.AbsoluteUri, options.Value.GeocodingLimit), Fetch, cancellationToken).ConfigureAwait(false);
        else { var fetched = await Fetch(cancellationToken).ConfigureAwait(false); result = new(fetched.Results, "miss", fetched.PhotonMilliseconds); }
        if (diagnostics is not null) diagnostics.Last = result;
        return result.Results;
    }

    private static IReadOnlyList<GeocodingResult> Map(JsonElement root)
    {
        var features = root.GetProperty("features");
        if (features.ValueKind != JsonValueKind.Array) throw new JsonException();
        var results = new List<GeocodingResult>();
        foreach (var feature in features.EnumerateArray())
        {
            var geometry = feature.GetProperty("geometry");
            if (geometry.GetProperty("type").GetString() != "Point") throw new JsonException();
            var coordinate = ProviderHttp.ReadCoordinate(geometry.GetProperty("coordinates"));
            var properties = feature.GetProperty("properties");
            var street = string.Join(" ", new[] { ProviderHttp.Text(properties, "housenumber"), ProviderHttp.Text(properties, "street") }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            var parts = new[] { ProviderHttp.Text(properties, "name"), street,
                ProviderHttp.Text(properties, "district"), ProviderHttp.Text(properties, "city"),
                ProviderHttp.Text(properties, "state"), ProviderHttp.Text(properties, "country") };
            var displayName = string.Join(", ", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Distinct());
            if (displayName.Length == 0) throw new JsonException();
            results.Add(new(displayName, coordinate, ProviderHttp.Text(properties, "city"), ProviderHttp.Text(properties, "country")));
        }
        return results;
    }
}
