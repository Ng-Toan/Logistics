using System.Text.Json;
using Logistics.Contracts.Geospatial;
namespace Logistics.Admin.Wpf.Services.Maps;

public static class MapInteractionMessage
{
    public static bool IsSource(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == MapTileOptions.Origin && uri.AbsolutePath == "/index.html" && uri.Query.Length == 0 && uri.Fragment.Length == 0;
    public static bool TryParse(string source, string json, out CoordinateDto? coordinate, out Guid? pointId)
    {
        coordinate = null; pointId = null;
        if (!IsSource(source)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json); var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return false;
            if (type.GetString() == "point-selected" && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var parsed)) { pointId = parsed; return true; }
            if (type.GetString() != "map-click" || !root.TryGetProperty("latitude", out var lat) || !root.TryGetProperty("longitude", out var lon) || lat.ValueKind != JsonValueKind.Number || lon.ValueKind != JsonValueKind.Number || !lat.TryGetDouble(out var latitude) || !lon.TryGetDouble(out var longitude)) return false;
            var value = new CoordinateDto { Latitude = latitude, Longitude = longitude }; if (!GeoApiClient.IsValidCoordinate(value)) return false;
            coordinate = value; return true;
        }
        catch (JsonException) { return false; }
    }
}
