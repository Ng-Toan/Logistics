using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Geospatial;

public sealed class RealBoundaryTests
{
    private const string DataPath = "data/geospatial/hcm-pre-merger-ocha2020.geojson";
    private const string Hash = "B2824166E64878DFF0572582C33628AC018CF62D20E1A0D763DCDAE88ECD451A";

    [Fact]
    public void OriginalBytesAndSinglePolygonFeature_MatchApprovedSnapshot()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, DataPath));
        Assert.Equal(Hash, Convert.ToHexString(SHA256.HashData(bytes)));
        var metadataBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "data/geospatial/boundary-source.json"));
        Assert.Equal("8A9961025CF47D0DDB7C820D133371056A169B31E13F4F8F2B5829E1C89A097B", Convert.ToHexString(SHA256.HashData(metadataBytes)));
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        Assert.Equal("FeatureCollection", root.GetProperty("type").GetString());
        Assert.Equal(1, root.GetProperty("features").GetArrayLength());
        Assert.Equal("Feature", root.GetProperty("features")[0].GetProperty("type").GetString());
        Assert.Equal("Polygon", root.GetProperty("features")[0].GetProperty("geometry").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(10.7725301, 106.6980365, true)]
    [InlineData(10.9071092, 106.7700918, false)]
    public void ApprovedSnapshot_ClassifiesBenThanhAndDiAn(double lat, double lon, bool expected)
    {
        var result = Create().Validate(new(lat, lon));
        Assert.Equal(expected, result.IsInServiceArea);
        Assert.Equal("hcm-pre-merger-ocha2020-v1", result.BoundaryVersion);
        Assert.Equal(!expected, result.Warning is not null);
    }

    [Fact]
    public void VertexReadFromOriginalExteriorBoundary_IsCovered()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, DataPath)));
        var pair = json.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("coordinates")[0][0];
        Assert.True(Create().Validate(new GeoCoordinate(pair[1].GetDouble(), pair[0].GetDouble())).IsInServiceArea);
    }

    [Fact]
    public void MissingFileOrWrongHash_IsUnavailable()
    {
        Assert.Null(Create(path: "data/geospatial/does-not-exist.geojson").Validate(new(10.7725301, 106.6980365)).IsInServiceArea);
        Assert.Null(Create(hash: new string('0', 64)).Validate(new(10.7725301, 106.6980365)).IsInServiceArea);
    }

    [Fact]
    public void RelativeBoundaryPath_UsesHostContentRootRatherThanWorkingDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "logistics-content-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data/geospatial"));
        var target = Path.Combine(root, DataPath);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, DataPath), target);
            Assert.True(Create(contentRoot: root).Validate(new(10.7725301, 106.6980365)).IsInServiceArea);
        }
        finally
        {
            File.Delete(target);
            Directory.Delete(Path.Combine(root, "data/geospatial"));
            Directory.Delete(Path.Combine(root, "data"));
            Directory.Delete(root);
        }
    }

    private static PolygonServiceAreaValidator Create(string? path = null, string? hash = null, string? contentRoot = null)
    {
        using var source = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "data/geospatial/boundary-source.json")));
        var metadata = source.RootElement;
        return new(Options.Create(new ServiceAreaOptions
        {
            BoundaryPath = path ?? DataPath,
            Source = metadata.GetProperty("attribution").GetString() + " " + metadata.GetProperty("sourceUrl").GetString(),
            License = metadata.GetProperty("sourceLicense").GetString(),
            Version = metadata.GetProperty("derivedDatasetVersion").GetString(),
            Sha256 = hash ?? metadata.GetProperty("derivedSha256").GetString()
        }), NullLogger<PolygonServiceAreaValidator>.Instance, new TestEnvironment { ContentRootPath = contentRoot ?? AppContext.BaseDirectory });
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Logistics.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
