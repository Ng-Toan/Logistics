using System.Globalization;
using System.Text.Json;
using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Infrastructure.Geospatial;

public sealed class OsrmRouteCostMatrixService(HttpClient client) : IRouteCostMatrixService
{
    public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
    {
        var coordinates = string.Join(";", points.Select(p => p.Longitude.ToString("R", CultureInfo.InvariantCulture) + "," + p.Latitude.ToString("R", CultureInfo.InvariantCulture)));
        return ProviderHttp.ReadAsync(client, $"table/v1/driving/{coordinates}?annotations=duration,distance", true, root =>
        {
            var code = root.GetProperty("code").GetString();
            if (code is "NoTable" or "NoSegment") throw new GeoProviderException(GeoFailure.NoRoute);
            if (code != "Ok") throw new JsonException();
            double?[][] Read(string name) => root.GetProperty(name).EnumerateArray().Select(row => row.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToArray()).ToArray();
            var matrix = new RouteCostMatrix(Read("durations"), Read("distances")); matrix.Validate(points.Count); return matrix;
        }, token);
    }
}
