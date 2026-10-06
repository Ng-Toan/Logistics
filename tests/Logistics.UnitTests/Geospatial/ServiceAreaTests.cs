using System.Security.Cryptography;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;

namespace Logistics.UnitTests.Geospatial;

public sealed class ServiceAreaTests
{
    // Synthetic geometry only tests the algorithm; this is NOT a TP.HCM boundary.
    private const string SyntheticPolygon = """
        {"type":"Polygon","coordinates":[[[100,10],[104,10],[104,14],[100,14],[100,10]],[[101,11],[103,11],[103,13],[101,13],[101,11]]]}
        """;

    [Theory]
    [InlineData(10.5, 100.5, true)]
    [InlineData(9, 100.5, false)]
    [InlineData(10, 100.5, true)]
    [InlineData(10, 100, true)]
    [InlineData(12, 102, false)]
    [InlineData(11, 102, true)]
    public void Polygon_HandlesInsideOutsideExteriorAndHoleBoundaries(double lat, double lon, bool expected)
    {
        WithFile(SyntheticPolygon, path =>
        {
            var result = Create(path).Validate(new GeoCoordinate(lat, lon));
            Assert.Equal(expected, result.IsInServiceArea);
            Assert.Equal("synthetic-unit-test", result.BoundaryVersion);
            Assert.Equal(!expected, result.Warning is not null);
        });
    }

    [Fact]
    public void MultiPolygon_IncludesSeparateComponents()
    {
        WithFile("""
            {"type":"Feature","geometry":{"type":"MultiPolygon","coordinates":[[[[100,10],[101,10],[101,11],[100,11],[100,10]]],[[[105,15],[106,15],[106,16],[105,16],[105,15]]]]}}
            """, path =>
        {
            var validator = Create(path);
            Assert.True(validator.Validate(new(15.5, 105.5)).IsInServiceArea);
            Assert.False(validator.Validate(new(12, 103)).IsInServiceArea);
        });
    }

    [Theory]
    [InlineData("broken-json")]
    [InlineData("{\"type\":\"Polygon\",\"coordinates\":[[[100,10],[104,14],[104,10],[100,14],[100,10]]]}")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[]}")]
    public void InvalidData_NeverClaimsInsideOrOutside(string json) => WithFile(json, path => Assert.Null(Create(path).Validate(new(10, 100)).IsInServiceArea));

    [Theory]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"geometry\":null}]}")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Point\",\"coordinates\":[100,10]}]}")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[100,10]}}]}")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Polygon\",\"coordinates\":[[[100,10],[104,14],[104,10],[100,14],[100,10]]]}}]}")]
    public void InvalidCollectionFeatureOrTopology_IsUnavailable(string json) =>
        WithFile(json, path => Assert.Null(Create(path).Validate(new(10, 100)).IsInServiceArea));

    [Fact]
    public void CollectionWithTwoValidFeatures_IsRejectedRatherThanSelectedOrUnioned()
    {
        var feature = "{\"type\":\"Feature\",\"geometry\":" + SyntheticPolygon + "}";
        WithFile("{\"type\":\"FeatureCollection\",\"features\":[" + feature + "," + feature + "]}",
            path => Assert.Null(Create(path).Validate(new(10.5, 100.5)).IsInServiceArea));
    }

    [Fact]
    public void CollectionWithSingleMultiPolygon_IsSupported()
    {
        WithFile("""
            {"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"MultiPolygon","coordinates":[[[[100,10],[101,10],[101,11],[100,11],[100,10]]]]}}]}
            """, path => Assert.True(Create(path).Validate(new(10.5, 100.5)).IsInServiceArea));
    }

    [Fact]
    public void MissingMetadataOrIntegrityMismatch_IsUnknown()
    {
        Assert.Null(new PolygonServiceAreaValidator(Options.Create(new ServiceAreaOptions()), NullLogger<PolygonServiceAreaValidator>.Instance, new TestEnvironment()).Validate(new(10.7725301, 106.6980365)).IsInServiceArea);
        WithFile(SyntheticPolygon, path =>
        {
            Assert.Null(Create(path, "wrong-hash").Validate(new(10.5, 100.5)).IsInServiceArea);
            Assert.Null(Create(path, omitSource: true).Validate(new(10.5, 100.5)).IsInServiceArea);
        });
    }

    private static PolygonServiceAreaValidator Create(string path, string? hash = null, bool omitSource = false) => new(
        Options.Create(new ServiceAreaOptions
        {
            BoundaryPath = path, Source = omitSource ? null : "synthetic-test", License = "test-only",
            Version = "synthetic-unit-test", Sha256 = hash ?? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        }), NullLogger<PolygonServiceAreaValidator>.Instance, new TestEnvironment());

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Logistics.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void WithFile(string json, Action<string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), "logistics-geo-test-" + Guid.NewGuid().ToString("N") + ".json");
        try { File.WriteAllText(path, json); check(path); }
        finally { File.Delete(path); }
    }
}
