using Logistics.Application.Geospatial;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Net;

namespace Logistics.UnitTests.Geospatial;

public sealed class ProviderTests
{
    private static readonly GeoCoordinate[] Points = [new(10.7725301, 106.6980365), new(10.9071092, 106.7700918), new(10.8, 106.7)];
    private const string RouteJson = """
        {"code":"Ok","routes":[{"distance":20950.5,"duration":1296.2,"legs":[{"distance":10000,"duration":600},{"distance":10950.5,"duration":696.2}],"geometry":{"type":"LineString","coordinates":[[106.698,10.772],[106.75,10.85],[106.77,10.907]]}}]}
        """;

    [Theory]
    [InlineData(91, 0)]
    [InlineData(-91, 0)]
    [InlineData(0, 181)]
    [InlineData(0, -181)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 0)]
    public void Coordinate_RejectsInvalidNumbers(double latitude, double longitude) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoCoordinate(latitude, longitude));

    [Fact]
    public void Coordinate_AcceptsExtremesAndUsesValueEquality() => Assert.Equal(new GeoCoordinate(-90, 180), new GeoCoordinate(-90, 180));

    [Fact]
    public async Task Photon_MapsAllCandidatesAndUnicodeWithoutServiceAreaFilter()
    {
        const string json = """
            {"features":[
             {"geometry":{"type":"Point","coordinates":[106.6980365,10.7725301]},"properties":{"name":"Chợ Bến Thành","city":"Thành phố Hồ Chí Minh","country":"Việt Nam"}},
             {"geometry":{"type":"Point","coordinates":[106.7700918,10.9071092]},"properties":{"name":"Chợ Dĩ An","city":"Dĩ An","country":"Việt Nam"}}]}
            """;
        using var handler = new StubHandler((_, _) => Task.FromResult(Response(json)));
        using var client = Client(handler);
        var result = await new PhotonGeocodingService(client, Options.Create(new GeoOptions())).GeocodeAsync("Chợ & Bến Thành", default);
        Assert.Equal(2, result.Count);
        Assert.Contains("Chợ Bến Thành", result[0].DisplayName);
        Assert.Contains("Chợ Dĩ An", result[1].DisplayName);
        Assert.Equal(Points[0], result[0].Coordinate);
        Assert.Contains("Chợ & Bến Thành", Uri.UnescapeDataString(handler.Uri!.Query));
        Assert.DoesNotContain("bbox", handler.Uri.Query);
        Assert.DoesNotContain("city=", handler.Uri.Query);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Photon_EmptyFeaturesIsValid()
    {
        using var client = Client(new StubHandler((_, _) => Task.FromResult(Response("{\"features\":[]}"))));
        Assert.Empty(await new PhotonGeocodingService(client, Options.Create(new GeoOptions())).GeocodeAsync("unknown", default));
    }

    [Fact]
    public async Task Osrm_PreservesOrderUnitsAndFullGeometryAcrossCultures()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
            using var handler = new StubHandler((_, _) => Task.FromResult(Response(RouteJson)));
            using var client = Client(handler);
            var result = await new OsrmRoutingService(client).CalculateAsync(Points, default);
            Assert.Contains("106.6980365,10.7725301;106.7700918,10.9071092;106.7,10.8", Uri.UnescapeDataString(handler.Uri!.AbsolutePath));
            Assert.Contains("geometries=geojson", handler.Uri.Query);
            Assert.Contains("overview=full", handler.Uri.Query);
            Assert.DoesNotContain("/trip/", handler.Uri.AbsolutePath);
            Assert.Equal(20950.5, result.DistanceMeters);
            Assert.Equal(1296.2, result.DurationSeconds);
            Assert.Equal(3, result.Geometry.Count);
            Assert.Equal(new GeoCoordinate(10.85, 106.75), result.Geometry[1]);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData(true, 200, "{\"code\":\"NoRoute\"}", GeoFailure.NoRoute)]
    [InlineData(true, 400, "{\"code\":\"NoRoute\"}", GeoFailure.NoRoute)]
    [InlineData(true, 400, "{\"code\":\"NoSegment\"}", GeoFailure.NoRoute)]
    [InlineData(true, 429, "secret-provider-body", GeoFailure.Http)]
    [InlineData(true, 400, "[]", GeoFailure.Http)]
    [InlineData(true, 400, "bad-json", GeoFailure.Http)]
    [InlineData(false, 500, "secret-provider-body", GeoFailure.Http)]
    [InlineData(true, 200, "broken-json", GeoFailure.InvalidResponse)]
    [InlineData(false, 200, "{}", GeoFailure.InvalidResponse)]
    [InlineData(false, 200, "{\"features\":[{\"geometry\":{\"type\":\"Point\",\"coordinates\":[0,91]},\"properties\":{\"name\":\"bad\"}}]}", GeoFailure.InvalidResponse)]
    [InlineData(true, 200, "{\"code\":\"Ok\",\"routes\":[]}", GeoFailure.InvalidResponse)]
    [InlineData(true, 200, "{\"code\":\"Ok\",\"routes\":[{\"distance\":-1,\"duration\":1}]}", GeoFailure.InvalidResponse)]
    [InlineData(true, 200, "{\"code\":\"Ok\",\"routes\":[{\"distance\":1,\"duration\":1,\"geometry\":{\"type\":\"LineString\",\"coordinates\":[[106,91],[107,10]]}}]}", GeoFailure.InvalidResponse)]
    public async Task Provider_DistinguishesNoRouteHttpAndMalformedPayload(bool osrm, int status, string body, GeoFailure expected)
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(Response(body, (HttpStatusCode)status)));
        using var client = Client(handler);
        var exception = await Assert.ThrowsAsync<GeoProviderException>(() => Invoke(client, osrm, default));
        Assert.Equal(expected, exception.Failure);
        Assert.DoesNotContain("secret-provider-body", exception.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_ClassifiesConnectionFailures(bool osrm)
    {
        using var client = Client(new StubHandler((_, _) => throw new HttpRequestException("secret connection detail")));
        var exception = await Assert.ThrowsAsync<GeoProviderException>(() => Invoke(client, osrm, default));
        Assert.Equal(GeoFailure.Connection, exception.Failure);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_TimeoutAndCallerCancellationAreDistinct(bool osrm)
    {
        using var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response("{}");
        });
        using var client = Client(handler);
        client.Timeout = TimeSpan.FromMilliseconds(50);
        var exception = await Assert.ThrowsAsync<GeoProviderException>(() => Invoke(client, osrm, default));
        Assert.Equal(GeoFailure.Timeout, exception.Failure);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Invoke(client, osrm, caller.Token));
    }

    private static async Task Invoke(HttpClient client, bool osrm, CancellationToken token)
    {
        if (osrm) await new OsrmRoutingService(client).CalculateAsync(Points, token);
        else await new PhotonGeocodingService(client, Options.Create(new GeoOptions())).GeocodeAsync("Chợ Bến Thành", token);
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler) { BaseAddress = new Uri("https://provider.invalid/") };
    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Calls++;
            return send(request, cancellationToken);
        }
    }
}

public class GeoTimeoutConfigurationTests
{
    [Theory]
    [InlineData(null, 15)]
    [InlineData(30, 30)]
    public void GeocodingCanUseIndependentTimeoutWhileRoutingKeepsOriginalBudget(int? geocodingSeconds, int expected)
    {
        var settings = new Dictionary<string, string?> { ["Geo:TimeoutSeconds"] = "15" };
        if (geocodingSeconds is not null) settings["Geo:GeocodingTimeoutSeconds"] = geocodingSeconds.ToString();
        var services = new ServiceCollection();
        services.AddGeospatial(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var photon = factory.CreateClient(nameof(IGeocodingService));
        using var osrm = factory.CreateClient(nameof(IRoutingService));
        Assert.Equal(new Uri("https://photon.komoot.io/"), photon.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(expected), photon.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(15), osrm.Timeout);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void InvalidGeocodingTimeoutIsRejected(int seconds)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geo:GeocodingTimeoutSeconds"] = seconds.ToString() }).Build();
        var services = new ServiceCollection(); services.AddGeospatial(config);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<GeoOptions>>().Value);
    }
}

public sealed class ReversePhotonTests
{
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>send(r,t); }
    private const string Valid="{\"features\":[{\"geometry\":{\"type\":\"Point\",\"coordinates\":[106.7,10.8]},\"properties\":{\"name\":\"Kho gợi ý\",\"street\":\"Đường tổng hợp\",\"city\":\"Hồ Chí Minh\"}}]}";
    [Fact]public async Task ReverseUsesInvariantLatLonAndSharesBoundedCacheButNeverForwardKey()
    {
        var calls=0;using var http=new HttpClient(new Handler((r,t)=>
        {
            calls++;Assert.Equal("/reverse",r.RequestUri!.AbsolutePath);Assert.Contains("lat=10.765433",r.RequestUri.Query);Assert.Contains("lon=106.123457",r.RequestUri.Query);Assert.Contains("limit=1",r.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Valid)});
        })){BaseAddress=new("https://fixture.invalid/")};
        using var cache=new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(5),1);
        var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache);
        var original=CultureInfo.CurrentCulture;try
        {
            CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("vi-VN");
            var result=await provider.ReverseAsync(new(10.765433,106.123457),default);Assert.Contains("Kho gợi ý",result.Single().DisplayName);
            Assert.Equal(10.8,result.Single().Coordinate.Latitude);
            await provider.ReverseAsync(new(10.765433,106.123457),default);Assert.Equal(1,calls);
            Assert.NotEqual(new GeocodingCacheKey("x","url",1),new GeocodingCacheKey("x","url",1,"reverse"));
        }
        finally{CultureInfo.CurrentCulture=original;}
    }
    [Theory][InlineData("{\"features\":[]}",false)][InlineData("invalid",true)][InlineData("{\"features\":[{}]}",true)]
    public async Task EmptyAndMalformedReverseResponsesAreDistinct(string body,bool error)
    {
        using var http=new HttpClient(new Handler((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)}))){BaseAddress=new("https://fixture.invalid/")};
        var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()));
        if(error)Assert.Equal(GeoFailure.InvalidResponse,(await Assert.ThrowsAsync<GeoProviderException>(()=>provider.ReverseAsync(new(10,106),default))).Failure);
        else Assert.Empty(await provider.ReverseAsync(new(10,106),default));
    }
    [Fact]public async Task ReverseDoesNotCacheFailureAndCallerCancellationPropagates()
    {
        var calls=0;using var http=new HttpClient(new Handler((_,t)=>++calls==1?throw new HttpRequestException():Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Valid)}))){BaseAddress=new("https://fixture.invalid/")};
        using var cache=new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(5),1);var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache);
        await Assert.ThrowsAsync<GeoProviderException>(()=>provider.ReverseAsync(new(10,106),default));
        Assert.Single(await provider.ReverseAsync(new(10,106),default));Assert.Equal(2,calls);
        using var cts=new CancellationTokenSource();cts.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>provider.ReverseAsync(new(10,106),cts.Token));
    }
}
