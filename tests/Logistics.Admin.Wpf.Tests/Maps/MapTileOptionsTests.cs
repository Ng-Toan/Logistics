using System.IO;
using Logistics.Admin.Wpf.Services.Maps;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Tests.Maps;

public class MapTileOptionsTests
{
    [Fact]
    public void VoyagerKeepsRequestBoundaryCredentials()
    {
        var options = Carto with { UrlTemplate = Carto.UrlTemplate.Replace("light_all", "voyager") };
        options.Validate();
        var browser = options.GetBrowserTileUrlTemplate().Replace("{z}", "16").Replace("{x}", "52191").Replace("{y}", "30795");
        Assert.True(options.TryAuthorizeBrowserTileRequest(browser, out var authorized)); Assert.True(options.IsTileRequest(authorized));
        Assert.False(options.TryAuthorizeBrowserTileRequest(browser.Replace("voyager", "light_all"), out _));
        Assert.DoesNotContain(options.ApiKey, JsonSerializer.Serialize(new { UrlTemplate = options.GetBrowserTileUrlTemplate(), options.Attributions }));
    }
    private static MapTileOptions Carto => Valid with
    {
        UrlTemplate = "https://basemaps.cartocdn.com/rastertiles/light_all/{z}/{x}/{y}.png?key={apiKey}",
        ApiKey = "unit-test-only+&/value",
        AdditionalAttributions = [new("© CARTO", "https://carto.com/attribution/")]
    };

    [Fact]
    public void BrowserConfigurationOmitsKeyAndOnlyExactTileRequestsAreAuthorized()
    {
        var browserTemplate = Carto.GetBrowserTileUrlTemplate();
        Assert.DoesNotContain(Carto.ApiKey, browserTemplate);
        Assert.DoesNotContain(Uri.EscapeDataString(Carto.ApiKey), browserTemplate);
        var browserUrl = browserTemplate.Replace("{z}", "12").Replace("{x}", "3261").Replace("{y}", "1924");
        Assert.True(Carto.TryAuthorizeBrowserTileRequest(browserUrl, out var authorized));
        Assert.True(Carto.IsTileRequest(authorized));
        Assert.Contains(Uri.EscapeDataString(Carto.ApiKey), authorized);
        Assert.False(Carto.TryAuthorizeBrowserTileRequest(browserUrl.Replace("cartocdn.com", "evil.test"), out _));
        Assert.False(Carto.TryAuthorizeBrowserTileRequest(browserUrl + "&extra=1", out _));
        Assert.False(Carto.TryAuthorizeBrowserTileRequest(browserUrl.Replace("light_all", "dark_all"), out _));
        Assert.False(Valid.TryAuthorizeBrowserTileRequest("https://tile.openstreetmap.org/12/1/1.png", out _));
        Assert.Throws<InvalidOperationException>(() => (Carto with { ApiKey = "" }).GetBrowserTileUrlTemplate());
        Assert.False((Carto with { ApiKey = "" }).TryAuthorizeBrowserTileRequest(browserUrl, out _));
    }

    [Fact]
    public void KeyIsEncodedAndOnlyConfiguredTileRequestsMatch()
    {
        Carto.Validate();
        var url = Carto.GetTileUrlTemplate().Replace("{z}", "12").Replace("{x}", "3261").Replace("{y}", "1924");
        Assert.Contains("key=" + Uri.EscapeDataString(Carto.ApiKey), url);
        Assert.True(Carto.IsTileRequest(url));
        Assert.False(Carto.IsTileRequest(url.Replace("light_all", "dark_all")));
        Assert.False(Carto.IsTileRequest(url.Replace(Uri.EscapeDataString(Carto.ApiKey), "wrong-test-value")));
        Assert.False(Carto.IsTileRequest("https://tile.openstreetmap.org/12/3261/1924.png"));
        Assert.Equal(2, Carto.Attributions.Count);
    }

    [Fact]
    public void MissingKeyStopsRequestsWithoutBreakingStructuralValidation()
    {
        var options = Carto with { ApiKey = "" };
        options.Validate();
        Assert.Throws<InvalidOperationException>(() => options.GetTileUrlTemplate());
        Assert.False(options.IsTileRequest("https://basemaps.cartocdn.com/rastertiles/light_all/12/1/1.png?key="));
    }

    [Fact]
    public void CredentialAndRawNetworkErrorsAreNotPrintable()
    {
        Assert.DoesNotContain(Carto.ApiKey, Carto.ToString());
        Assert.DoesNotContain(Carto.ApiKey, JsonSerializer.Serialize(Carto));
        Assert.DoesNotContain("ApiKey", JsonSerializer.Serialize(Carto));
        Assert.Equal("net::ERR_CONNECTION_REFUSED", MapTileOptions.SafeNetworkError("net::ERR_CONNECTION_REFUSED"));
        Assert.Equal("lỗi mạng", MapTileOptions.SafeNetworkError("failed https://example.test/?key=test-only"));
        Assert.Equal("lỗi mạng", MapTileOptions.SafeNetworkError(null));
        var exception = Assert.Throws<InvalidOperationException>(() => (Carto with
        {
            UrlTemplate = "https://tiles.example.test/{z}/{x}/{y}.png?key=unit-test-only"
        }).Validate());
        Assert.DoesNotContain("key=unit-test-only", exception.Message);
        Assert.Throws<InvalidOperationException>(() => (Carto with
        {
            UrlTemplate = Carto.UrlTemplate.Replace("{apiKey}", "validation-only")
        }).Validate());
    }

    [Fact]
    public void LoadsLocalKeyAfterCommonConfigurationAndSanitizesMalformedJson()
    {
        var directory = Path.Combine(Path.GetTempPath(), "logistics-map-options-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var common = new { MapTiles = new
            {
                Carto.UrlTemplate, Carto.UserAgent, Carto.AttributionText, Carto.AttributionUrl,
                Carto.MaxZoom, Carto.AdditionalAttributions
            }};
            File.WriteAllText(Path.Combine(directory, "mapsettings.json"), JsonSerializer.Serialize(common));
            Assert.Equal("", MapTileOptions.LoadFromDirectory(directory).ApiKey);
            var localPath = Path.Combine(directory, "mapsettings.local.json");
            File.WriteAllText(localPath, JsonSerializer.Serialize(new { MapTiles = new { ApiKey = "test-local-only" } }));
            var loaded = MapTileOptions.LoadFromDirectory(directory);
            Assert.Equal("test-local-only", loaded.ApiKey);
            Assert.Equal(Carto.UrlTemplate, loaded.UrlTemplate);
            Assert.Equal(2, loaded.Attributions.Count);
            File.WriteAllText(localPath, "{\"MapTiles\":{\"ApiKey\":\"test-local-only\" BROKEN");
            var exception = Assert.Throws<InvalidOperationException>(() => MapTileOptions.LoadFromDirectory(directory));
            Assert.DoesNotContain("test-local-only", exception.ToString());
            Assert.Null(exception.InnerException);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void RejectsUnlinkedAttributionAndUnsupportedKeyPlaceholder()
    {
        Assert.Throws<InvalidOperationException>(() => (Carto with
        {
            AdditionalAttributions = [new("© CARTO", "http://carto.com/attribution/")]
        }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Carto with { UrlTemplate = Carto.UrlTemplate.Replace("{apiKey}", "{secret}") }).Validate());
    }
    private static MapTileOptions Valid => new("https://tile.openstreetmap.org/{z}/{x}/{y}.png",
        "Logistics-Admin-MapTest/1.0 (+https://github.com/Ng-Toan/Logistics)",
        "© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright", 19);

    [Fact]
    public void RecognizesOnlyConfiguredTileRequests()
    {
        Valid.Validate();
        Assert.True(Valid.IsTileRequest("https://tile.openstreetmap.org/12/3261/1924.png"));
        Assert.False(Valid.IsTileRequest("https://other.test/12/3261/1924.png"));
        Assert.False(Valid.IsTileRequest("https://tile.openstreetmap.org/12/3261/1924.png?unrelated=1"));
        Assert.False(Valid.IsTileRequest(MapTileOptions.Origin + "/index.html"));
        var replacement = Valid with { UrlTemplate = "https://tiles.example.test/map/{z}/{x}/{y}.png" };
        replacement.Validate();
        Assert.True(replacement.IsTileRequest("https://tiles.example.test/map/12/3261/1924.png"));
    }

    [Theory]
    [InlineData("http://tile.openstreetmap.org/{z}/{x}/{y}.png")]
    [InlineData("https://tile.openstreetmap.org/{z}/{x}.png")]
    [InlineData("https://tile.openstreetmap.org/{s}/{z}/{x}/{y}.png")]
    public void RejectsInvalidTemplates(string template) =>
        Assert.Throws<InvalidOperationException>(() => (Valid with { UrlTemplate = template }).Validate());

    [Fact]
    public void RejectsMissingIdentityOrAttribution()
    {
        Assert.Throws<InvalidOperationException>(() => (Valid with { UserAgent = "Mozilla/5.0" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Valid with { UserAgent = "Logistics-\r\nBad" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Valid with { AttributionText = "" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Valid with { MaxZoom = 30 }).Validate());
        Assert.Throws<InvalidOperationException>(() => MapTileOptions.FromConfiguration(new ConfigurationBuilder().Build()));
    }
}
