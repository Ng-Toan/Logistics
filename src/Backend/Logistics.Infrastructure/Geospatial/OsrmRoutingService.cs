using System.Globalization;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Infrastructure.Geospatial;

public sealed class OsrmRoutingService(HttpClient client) : IRoutingService
{
    public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken cancellationToken)
    {
        if (coordinates is null || coordinates.Count < 2 || coordinates.Any(point => point is null))
            throw new BadRequestException("Tuyến đường cần ít nhất hai tọa độ hợp lệ.");
        var locations = string.Join(";", coordinates.Select(point =>
            point.Longitude.ToString("R", CultureInfo.InvariantCulture) + "," + point.Latitude.ToString("R", CultureInfo.InvariantCulture)));
        // The extraction Lua profile determines vehicle restrictions, not the path label.
        return ProviderHttp.ReadAsync(client,
            $"route/v1/driving/{locations}?alternatives=false&steps=false&geometries=geojson&overview=full",
            true, root => Map(root, coordinates.Count), cancellationToken);
    }

    private static RouteCalculationResult Map(JsonElement root, int pointCount)
    {
        var code = root.GetProperty("code").GetString();
        if (code is "NoRoute" or "NoSegment") throw new GeoProviderException(GeoFailure.NoRoute);
        if (code != "Ok") throw new JsonException();
        var routes = root.GetProperty("routes");
        if (routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() == 0) throw new JsonException();
        var route = routes[0];
        var distance = route.GetProperty("distance").GetDouble();
        var duration = route.GetProperty("duration").GetDouble();
        if (!double.IsFinite(distance) || distance < 0 || !double.IsFinite(duration) || duration < 0) throw new JsonException();
        var geometry = route.GetProperty("geometry");
        if (geometry.GetProperty("type").GetString() != "LineString") throw new JsonException();
        var points = geometry.GetProperty("coordinates").EnumerateArray().Select(ProviderHttp.ReadCoordinate).ToArray();
        if (points.Length < 2) throw new JsonException();
        var legs = route.GetProperty("legs").EnumerateArray().Select(leg => new RouteLegResult(
            leg.GetProperty("distance").GetDouble(), leg.GetProperty("duration").GetDouble())).ToArray();
        var result = new RouteCalculationResult(distance, duration, points) { Legs = legs };
        RouteLegMapping.ValidateAndMap(result, pointCount);
        return result;
    }
}
