using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;

namespace Logistics.Infrastructure.Geospatial;

public sealed class PolygonServiceAreaValidator : IServiceAreaValidator
{
    private readonly Geometry? _boundary;
    private readonly string? _version;
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    public PolygonServiceAreaValidator(IOptions<ServiceAreaOptions> options, ILogger<PolygonServiceAreaValidator> logger, IHostEnvironment environment)
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.BoundaryPath) || string.IsNullOrWhiteSpace(config.Source) ||
            string.IsNullOrWhiteSpace(config.License) || string.IsNullOrWhiteSpace(config.Version) || string.IsNullOrWhiteSpace(config.Sha256))
        {
            logger.LogWarning("Service area validation is unavailable: boundary data and provenance are required.");
            return;
        }
        try
        {
            var path = Path.GetFullPath(config.BoundaryPath, environment.ContentRootPath);
            var bytes = File.ReadAllBytes(path);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(config.Sha256, StringComparison.OrdinalIgnoreCase)) throw new JsonException();
            using var document = JsonDocument.Parse(bytes);
            _boundary = ReadGeometry(document.RootElement);
            if (_boundary.IsEmpty || !_boundary.IsValid) throw new JsonException();
            _version = config.Version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException)
        {
            _boundary = null;
            // Do not log the local file path or file contents.
            logger.LogWarning("Service area validation is unavailable: boundary data failed integrity or geometry validation.");
        }
    }

    public ServiceAreaResult Validate(GeoCoordinate coordinate)
    {
        if (_boundary is null) return new(coordinate, null, "Chưa xác minh vùng phục vụ: thiếu dữ liệu ranh giới hợp lệ.", null);
        // Covers includes exterior and hole boundaries; interiors of holes are outside.
        var inside = _boundary.Covers(Factory.CreatePoint(new Coordinate(coordinate.Longitude, coordinate.Latitude)));
        return new(coordinate, inside, inside ? null : "Điểm nằm ngoài vùng phục vụ TP.HCM cũ trước sáp nhập 2025.", _version);
    }

    private static Geometry ReadGeometry(JsonElement root)
    {
        // A collection must identify exactly one Feature; never select the first or union features.
        var type = root.GetProperty("type").GetString();
        if (type == "FeatureCollection")
        {
            var features = root.GetProperty("features");
            if (features.ValueKind != JsonValueKind.Array || features.GetArrayLength() != 1 ||
                features[0].GetProperty("type").GetString() != "Feature") throw new JsonException();
            return ReadFeature(features[0]);
        }
        if (type == "Feature") return ReadFeature(root);
        var coordinates = root.GetProperty("coordinates");
        return type switch
        {
            "Polygon" => ReadPolygon(coordinates),
            "MultiPolygon" => Factory.CreateMultiPolygon(coordinates.EnumerateArray().Select(ReadPolygon).ToArray()),
            _ => throw new JsonException()
        };
    }

    private static Geometry ReadFeature(JsonElement feature)
    {
        var geometry = feature.GetProperty("geometry");
        if (geometry.GetProperty("type").GetString() is not ("Polygon" or "MultiPolygon")) throw new JsonException();
        return ReadGeometry(geometry);
    }

    private static Polygon ReadPolygon(JsonElement coordinates)
    {
        var rings = coordinates.EnumerateArray().Select(ring =>
        {
            var points = ring.EnumerateArray().Select(pair =>
            {
                var point = ProviderHttp.ReadCoordinate(pair);
                return new Coordinate(point.Longitude, point.Latitude);
            }).ToArray();
            if (points.Length < 4 || !points[0].Equals2D(points[^1])) throw new JsonException();
            return Factory.CreateLinearRing(points);
        }).ToArray();
        if (rings.Length == 0) throw new JsonException();
        return Factory.CreatePolygon(rings[0], rings.Skip(1).ToArray());
    }
}
